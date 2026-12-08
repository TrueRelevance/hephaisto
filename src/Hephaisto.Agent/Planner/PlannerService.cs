using System.Collections.Concurrent;
using System.Text.Json;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Persistence.Repositories;
using Hephaisto.Agent.Web;
using Hephaisto.Core;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Planning;
using Microsoft.Extensions.Options;

namespace Hephaisto.Agent.Planner;

public enum PlannerState
{
    /// <summary><c>github.planner.enabled</c> is not set, or GitHub is off.</summary>
    Off = 0,

    /// <summary>A board was read. <see cref="PlannerSnapshot.Problem"/> says when the newest read failed and this is an older one.</summary>
    Read = 1,

    /// <summary>No board was ever read, and <see cref="PlannerSnapshot.Problem"/> says why.</summary>
    Unreadable = 2,
}

/// <summary>The board as the planner presents it, at one moment.</summary>
/// <param name="Assignees">The logins an issue can be assigned to: the agent's own account first, then the configured ones.</param>
/// <param name="Repositories">Where a new issue can be opened, the one chosen unless somebody picks another first.</param>
public sealed record PlannerSnapshot(
    PlannerState State,
    string? Problem,
    DateTimeOffset? ReadAt,
    Board? Board,
    IReadOnlyList<PlannerEntry> Entries,
    IReadOnlyList<PlannerGroup> Groups,
    IReadOnlyList<BoardItem> ClosedToday,
    IReadOnlyList<string> Assignees,
    string? BotLogin,
    IReadOnlyList<string>? Repositories = null)
{
    public static readonly PlannerSnapshot Off = new(PlannerState.Off, null, null, null, [], [], [], [], null);

    public IReadOnlyList<string> NewIssueRepositories => Repositories ?? [];

    public PlannerEntry? Entry(string itemId) => Entries.FirstOrDefault(e => e.Item.ItemId == itemId);

    /// <summary>What is being worked on right now, when anything is.</summary>
    public PlannerEntry? Active => Entries.FirstOrDefault(e => e.Active);
}

public enum PlannerActionOutcome
{
    Done = 0,

    /// <summary>The item, the field or the option is not on the board.</summary>
    NotFound = 1,

    /// <summary>GitHub said no. Nothing was changed.</summary>
    Refused = 2,

    /// <summary>The planner is off.</summary>
    Off = 3,

    /// <summary>The actor is one that may not decide: a model's name, or the system's.</summary>
    Forbidden = 4,
}

/// <param name="ItemId">The item a new issue became. Only for an issue that was opened.</param>
public sealed record PlannerActionResult(PlannerActionOutcome Outcome, string Message, PlannerSnapshot Snapshot, string? ItemId = null, BoardItem? Opened = null)
{
    public bool Done => Outcome == PlannerActionOutcome.Done;
}

/// <summary>A new issue, as a person wrote it on the planner.</summary>
/// <param name="Fields">Field name to option name, for the board's single-select fields.</param>
public sealed record PlannerNewIssue(string Repository, string Title, string? Body, string? Type, IReadOnlyDictionary<string, string> Fields);

/// <summary>Claude's newest analysis of an issue, as the comment the agent posted holds it.</summary>
/// <param name="Body">The comment without its marker: markdown a model wrote about somebody else's text.</param>
public sealed record PlannerAnalysis(string Body, DateTimeOffset At, string Url);

/// <summary>
/// The planner (v0.15.0): one project's issues, read when a person looks, and the writes one
/// click of theirs makes.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing here writes by itself.</b> A write is a click. That is why the agent's mode does not
/// gate it - like closing an incident, it is the person's act and not the agent's - and why this
/// file is the only place that may call the client's writes for a project, a label or an assignee
/// (<c>GitHubClientTests</c> holds that).
/// </para>
/// <para>
/// <b>The board is read ahead of anybody looking</b> (#306): a whole board is a GraphQL page per 50
/// items, one after the other, and TR Planning's 169 items took 13 seconds - which a page load
/// used to wait for after every start and every half minute of quiet. <see cref="PlannerWarmer"/>
/// reads it at startup and every <see cref="WarmEvery"/> through <see cref="WarmAsync"/>, which
/// fetches without holding the gate, so a click or a page load is never queued behind it. Four
/// GraphQL points a read; reads only.
/// </para>
/// <para>
/// <b>The last read is served for <see cref="KeepFor"/></b>, a little longer than the warm period, so
/// a page load takes the kept board and a late warm read does not make anybody wait. "Refresh"
/// still reads while the person waits. A write does not read again: it changes the kept board the
/// way GitHub was just told to, so the item shows what was clicked rather than what a read replica
/// has not heard of yet - and a warm read that was already on its way when a click landed is
/// dropped rather than allowed to put the click back (<c>patches</c>).
/// </para>
/// <para>
/// <b>No audit, no action.</b> The row is written before GitHub is called, under the person's
/// name. A refusal is a second row, so the trail never says something happened that did not.
/// </para>
/// </remarks>
public sealed class PlannerService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<GitHubOptions> options,
    IClock clock,
    ILogger<PlannerService> logger)
{
    /// <summary>How long a read is served without asking GitHub again. Longer than <see cref="WarmEvery"/>, so a warm board is never older than this.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(3);

    /// <summary>How often <see cref="PlannerWarmer"/> reads the board while the planner is on.</summary>
    public static readonly TimeSpan WarmEvery = TimeSpan.FromMinutes(2);

    public const string AuditField = "planner.field";
    public const string AuditClose = "planner.close";
    public const string AuditDay = "planner.day";
    public const string AuditAssign = "planner.assign";
    public const string AuditRefused = "planner.refused";
    public const string AuditCreate = "planner.create";
    public const string AuditTriage = "planner.triage";
    public const string AuditTriaged = "planner.triaged";
    public const string AuditSchedule = "planner.schedule";
    public const string AuditComment = "planner.comment";
    public const string AuditActive = "planner.active";
    public const string AuditEdit = "planner.edit";

    /// <summary>A person's decision on a verdict of the weekly review (#312): agree, move, unsure. Its history.</summary>
    public const string AuditReview = "planner.review";

    /// <summary>A move of the board's rules (<see cref="BoardFlow"/>): nobody's click, the agent's own.</summary>
    public const string AuditStatus = "planner.status";

    /// <summary>An issue handed to a coding agent, or taken back (v0.16.0).</summary>
    public const string AuditAgent = "planner.agent";

    /// <summary>The name the board's rules write under: on the issue's activity line and in the audit.</summary>
    public const string RulesActor = "Hephaisto (board rules)";

    public const int MaxComment = 60_000;

    /// <summary>What begins every comment the agent posts with Claude's analysis. Only one by the agent's own account counts.</summary>
    public const string AnalysisMarker = "<!-- hephaisto:triage";

    public const int MaxTitle = 256;
    public const int MaxBody = 60_000;

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim gate = new(1, 1);

    private PlannerSnapshot? kept;
    private string? botLogin;

    /// <summary><see cref="Notes"/>: by issue reference, with the issue's UpdatedAt when they were read.</summary>
    private readonly ConcurrentDictionary<string, (DateTimeOffset UpdatedAt, IssueNotes Notes)> notes = new(StringComparer.OrdinalIgnoreCase);

    // The activity comment of each issue it was written on, with its body: so a click edits it
    // without reading the issue's comments first. Lost on a restart; then they are read once.
    private readonly ConcurrentDictionary<string, (long Id, string Body)> activity = new(StringComparer.OrdinalIgnoreCase);

    // What the board's rules moved lately, by item: a read that has not heard of the move yet
    // would otherwise ask for it again - and write a second line for it.
    private readonly Dictionary<string, (BoardStage To, DateTimeOffset At)> ruled = [];

    private static readonly TimeSpan RuledFor = TimeSpan.FromMinutes(15);

    // How many times a click has changed the kept board. Under the gate, like kept itself: a warm
    // read notes it before fetching and drops what it fetched if it moved meanwhile.
    private long patches;

    /// <summary>
    /// The kept board changed: it was read, or a click changed it. For the navigation's badge,
    /// which shows the day's plan on every page and asks GitHub nothing. Whoever listens takes
    /// itself off again when it goes away - this service outlives every circuit.
    /// </summary>
    public event Action? Changed;

    public bool Enabled => options.CurrentValue is { Enabled: true, Planner.Enabled: true };

    /// <summary>What was last read, without asking GitHub. For the navigation, which may not cost a request per tab.</summary>
    public PlannerSnapshot? Kept => Enabled ? kept : null;

    /// <summary>
    /// The board. Asks GitHub when nothing is kept, when what is kept is older than
    /// <see cref="KeepFor"/>, or when <paramref name="refresh"/> says so. A read that fails keeps
    /// the last good board and says what went wrong.
    /// </summary>
    public async Task<PlannerSnapshot> ReadAsync(bool refresh, CancellationToken ct)
    {
        if (!Enabled)
        {
            return PlannerSnapshot.Off;
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await ReadLockedAsync(refresh, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<PlannerActionResult> SetFieldAsync(string itemId, string field, string option, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            if (board.Field(field) is not { } boardField)
            {
                return (PlannerActionOutcome.NotFound, $"the board has no field '{field}'", null);
            }

            if (boardField.Options.FirstOrDefault(o => string.Equals(o.Name, option, StringComparison.OrdinalIgnoreCase)) is not { } chosen)
            {
                return (PlannerActionOutcome.NotFound, $"'{option}' is not an option of {boardField.Name}", null);
            }

            var item = entry.Item;
            var before = item.Field(boardField.Name);

            await AuditAsync(AuditField, actor, $"{boardField.Name} of {item.Reference} set to {chosen.Name}", item,
                new { field = boardField.Name, from = before, to = chosen.Name }, ct, origin).ConfigureAwait(false);

            var set = await client.SetProjectFieldAsync(board.Id, item.ItemId, boardField.Id, chosen.Id, ct).ConfigureAwait(false);

            if (!set.Ok)
            {
                return (PlannerActionOutcome.Refused, set.Describe(), null);
            }

            var fields = new Dictionary<string, string>(item.Fields, StringComparer.OrdinalIgnoreCase) { [boardField.Name] = chosen.Name };

            var changedAt = new Dictionary<string, DateTimeOffset>(item.FieldsChangedAt ?? new Dictionary<string, DateTimeOffset>(), StringComparer.OrdinalIgnoreCase) { [boardField.Name] = clock.UtcNow };

            return (PlannerActionOutcome.Done, $"{boardField.Name} set to {chosen.Name}", item with { Fields = fields, FieldsChangedAt = changedAt });
        });

    public async Task<PlannerActionResult> CloseAsync(string itemId, bool notPlanned, string actor, CancellationToken ct, AuditOrigin? origin = null, string? comment = null)
    {
        // A reason given with the click is the person's comment, posted before the issue closes
        // (#339): when GitHub or the rules refuse it, the issue stays open and nothing is lost.
        if (Enabled && !string.IsNullOrWhiteSpace(comment))
        {
            var snapshot = await ReadAsync(refresh: false, ct).ConfigureAwait(false);

            if (snapshot.Entry(itemId) is not { } entry)
            {
                return new(PlannerActionOutcome.NotFound, "that item is not among the board's open issues", snapshot);
            }

            var (outcome, message, _) = await CommentAsync(entry.Item.Repository, entry.Item.Number, comment, actor, ct, origin).ConfigureAwait(false);

            if (outcome != PlannerActionOutcome.Done)
            {
                return new(outcome, $"the reason was not posted, so the issue is still open: {message}", snapshot);
            }

            var closed = await CloseOnlyAsync(itemId, notPlanned, actor, ct, origin).ConfigureAwait(false);

            return closed.Done ? closed with { Message = $"{closed.Message}, the reason is on the issue" }
                : closed with { Message = $"the reason is on the issue, but it is still open: {closed.Message}" };
        }

        return await CloseOnlyAsync(itemId, notPlanned, actor, ct, origin).ConfigureAwait(false);
    }

    private Task<PlannerActionResult> CloseOnlyAsync(string itemId, bool notPlanned, string actor, CancellationToken ct, AuditOrigin? origin) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var item = entry.Item;
            var how = notPlanned ? "not planned" : "done";

            await AuditAsync(AuditClose, actor, $"{item.Reference} closed as {how}", item, new { reason = how }, ct, origin).ConfigureAwait(false);

            var closed = await client.CloseIssueAsync(item.IssueId, notPlanned, ct).ConfigureAwait(false);

            if (!closed.Ok)
            {
                return (PlannerActionOutcome.Refused, closed.Describe(), null);
            }

            // Closed is closed: a Status GitHub would not set is said, and the board's rules set it on the next read.
            var (refused, done, moved) = await StageAsync(client, board, item with { Open = false, ClosedAt = clock.UtcNow }, BoardStage.Done, forwardOnly: false, ct).ConfigureAwait(false);

            return (PlannerActionOutcome.Done, $"closed as {how}{Moved(moved)}{(refused is null ? string.Empty : $"; Status not set: {refused}")}", done);
        });

    /// <summary>
    /// Sets the day: <see cref="PlannerQueue.TodayLabel"/>, <see cref="PlannerQueue.NotTodayLabel"/>,
    /// or neither. Whatever of the two is on the issue is taken off first, also the one that is
    /// asked for - a label that is already there would keep its old date, and the date is what
    /// says which day it is for.
    /// </summary>
    public Task<PlannerActionResult> SetDayAsync(string itemId, PlannerDay day, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var item = entry.Item;
            var word = DayWord(day);

            await AuditAsync(AuditDay, actor, $"{item.Reference}: {word}", item, new { day = word, was = DayWord(entry.Day) }, ct, origin).ConfigureAwait(false);

            var (refused, changed) = await ApplyDayAsync(client, board, item, day, ct).ConfigureAwait(false);

            if (refused is not null)
            {
                return (PlannerActionOutcome.Refused, refused, changed);
            }

            if (day != PlannerDay.Today)
            {
                return (PlannerActionOutcome.Done, word, changed);
            }

            // Planned for today is next up: the board shows it under Ready.
            var (notMoved, ready, moved) = await StageAsync(client, board, changed, BoardStage.Ready, forwardOnly: true, ct).ConfigureAwait(false);

            return notMoved is not null
                ? (PlannerActionOutcome.Refused, $"{word}, and the Status was not set: {notMoved}", ready)
                : (PlannerActionOutcome.Done, word + Moved(moved), ready);
        });

    /// <summary>
    /// The labels of the day as <paramref name="day"/> says, and the board's day field emptied.
    /// A day other than today takes <see cref="PlannerQueue.ActiveLabel"/> off too: what is not
    /// planned for today is not worked on today. The item as it is now, also after a refusal.
    /// </summary>
    private async Task<(string? Refused, BoardItem Item)> ApplyDayAsync(IGitHubClient client, Board board, BoardItem item, PlannerDay day, CancellationToken ct)
    {
        var labels = item.Labels.ToList();
        string[] off = day == PlannerDay.Today
            ? [PlannerQueue.TodayLabel, PlannerQueue.NotTodayLabel]
            : [PlannerQueue.TodayLabel, PlannerQueue.NotTodayLabel, PlannerQueue.ActiveLabel];

        foreach (var label in off)
        {
            if (labels.FirstOrDefault(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase)) is not { } present)
            {
                continue;
            }

            var removed = await client.RemoveLabelAsync(item.Repository, item.Number, present.Name, ct).ConfigureAwait(false);

            // Not found: somebody took it off on GitHub since the board was read. That is what was wanted.
            if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
            {
                return (removed.Describe(), item with { Labels = labels });
            }

            labels.Remove(present);
        }

        if (day != PlannerDay.Undecided)
        {
            var name = day == PlannerDay.Today ? PlannerQueue.TodayLabel : PlannerQueue.NotTodayLabel;
            var added = await client.AddLabelAsync(item.Repository, item.Number, name, ct).ConfigureAwait(false);

            if (!added.Ok)
            {
                return (added.Describe(), item with { Labels = labels });
            }

            labels.Add(new BoardLabel(name, clock.UtcNow));
        }

        // A day decided now replaces a later day planned before: the date would make it
        // planned again, or left over, on a day nobody chose any more.
        var (cleared, dates) = await ClearPlannedAsync(client, board, item, ct).ConfigureAwait(false);

        return cleared is { } refused
            ? (refused, item with { Labels = labels })
            : (null, item with { Labels = labels, Dates = dates });
    }

    /// <summary>
    /// Starts or stops working on an item: <see cref="PlannerQueue.ActiveLabel"/> on it, and off
    /// every other open issue of the board - one thing at a time. Only an item planned for today
    /// can be started; one left over from an earlier day is planned for today again with it.
    /// </summary>
    public Task<PlannerActionResult> SetActiveAsync(string itemId, bool active, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActManyAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var item = entry.Item;
            var label = item.Labels.FirstOrDefault(l => string.Equals(l.Name, PlannerQueue.ActiveLabel, StringComparison.OrdinalIgnoreCase));

            if (!active)
            {
                if (label is null)
                {
                    return (PlannerActionOutcome.Done, "it was not being worked on", []);
                }

                await AuditAsync(AuditActive, actor, $"{item.Reference}: no longer worked on", item, new { active = false }, ct, origin).ConfigureAwait(false);

                var removed = await client.RemoveLabelAsync(item.Repository, item.Number, label.Name, ct).ConfigureAwait(false);

                if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
                {
                    return (PlannerActionOutcome.Refused, removed.Describe(), []);
                }

                var stopped = item with { Labels = [.. item.Labels.Where(l => !ReferenceEquals(l, label))] };

                // Back to Ready, but only from In progress: a pull request may have moved it on meanwhile.
                if (Statuses.Stage(stopped.Field(PlannerQueue.StatusField)) != BoardStage.InProgress)
                {
                    return (PlannerActionOutcome.Done, "no longer worked on", [stopped]);
                }

                var (notMoved, back, moved) = await StageAsync(client, board, stopped, BoardStage.Ready, forwardOnly: false, ct).ConfigureAwait(false);

                return notMoved is not null
                    ? (PlannerActionOutcome.Refused, $"no longer worked on, and the Status was not set: {notMoved}", [back])
                    : (PlannerActionOutcome.Done, "no longer worked on" + Moved(moved), [back]);
            }

            if (entry.Day != PlannerDay.Today)
            {
                // Like a field the board does not have: refused before anything is written, not by GitHub.
                return (PlannerActionOutcome.NotFound, "only an issue planned for today can be worked on now: plan it for today first", []);
            }

            var was = kept?.Active;

            await AuditAsync(AuditActive, actor, $"{item.Reference}: worked on now", item,
                new { active = true, was = was is null || was.Item.ItemId == item.ItemId ? null : was.Item.Reference }, ct, origin).ConfigureAwait(false);

            var changed = new List<BoardItem>();

            // Off the others first: should GitHub refuse halfway, nothing shows two at once.
            foreach (var other in board.Items.Where(i => i.Open && i.ItemId != item.ItemId).ToList())
            {
                if (other.Labels.FirstOrDefault(l => string.Equals(l.Name, PlannerQueue.ActiveLabel, StringComparison.OrdinalIgnoreCase)) is not { } on)
                {
                    continue;
                }

                var removed = await client.RemoveLabelAsync(other.Repository, other.Number, on.Name, ct).ConfigureAwait(false);

                if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
                {
                    return (PlannerActionOutcome.Refused, $"{other.Reference} is still worked on: {removed.Describe()}", changed);
                }

                changed.Add(other with { Labels = [.. other.Labels.Where(l => !ReferenceEquals(l, on))] });
            }

            if (entry.CarriedOver)
            {
                var (refused, planned) = await ApplyDayAsync(client, board, item, PlannerDay.Today, ct).ConfigureAwait(false);
                item = planned;

                if (refused is not null)
                {
                    return (PlannerActionOutcome.Refused, refused, [.. changed, item]);
                }
            }

            if (label is null)
            {
                var added = await client.AddLabelAsync(item.Repository, item.Number, PlannerQueue.ActiveLabel, ct).ConfigureAwait(false);

                if (!added.Ok)
                {
                    return (PlannerActionOutcome.Refused, added.Describe(), [.. changed, item]);
                }

                item = item with { Labels = [.. item.Labels, new BoardLabel(PlannerQueue.ActiveLabel, clock.UtcNow)] };
            }

            var (stageRefused, started, stageMoved) = await StageAsync(client, board, item, BoardStage.InProgress, forwardOnly: true, ct).ConfigureAwait(false);

            return stageRefused is not null
                ? (PlannerActionOutcome.Refused, $"worked on now, and the Status was not set: {stageRefused}", [.. changed, started])
                : (PlannerActionOutcome.Done, "worked on now" + Moved(stageMoved), [.. changed, started]);
        });

    /// <summary>
    /// Hands an item to a coding agent (v0.16.0), or takes it back: the agents' label
    /// (<see cref="GitHubAgentOptions.Label"/>) on the issue and the Status forward to In progress,
    /// or the label off and - only from In progress - back to Ready. The runner on the developer
    /// machine reads the label and starts the agent; nothing here starts anything.
    /// </summary>
    /// <param name="message">
    /// What the agent is asked (on only): posted first, as a comment of the agent's account with
    /// <see cref="PlannerComment.AgentMessage"/>'s marker, which the runner hands to the session
    /// once - in its first message when it starts one, or when its turn is over when one runs. On
    /// an issue that is with an agent already, sending the message is all this changes.
    /// </param>
    public Task<PlannerActionResult> SetAgentAsync(string itemId, bool on, string actor, CancellationToken ct, AuditOrigin? origin = null, string? message = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var agents = options.CurrentValue.Agents;

            if (!agents.Enabled)
            {
                return (PlannerActionOutcome.NotFound, "coding agents are off on this install", null);
            }

            var item = entry.Item;
            var text = on ? message?.Trim() : null;

            if (text is { Length: > MaxComment })
            {
                return (PlannerActionOutcome.NotFound, $"a message holds at most {MaxComment} characters", null);
            }

            var sent = string.Empty;

            if (!string.IsNullOrEmpty(text))
            {
                await AuditAsync(AuditAgent, actor, $"{item.Reference}: a message for the agent", item, new { agent = true, message = text.Length }, ct, origin).ConfigureAwait(false);

                var posted = await client.CreateCommentAsync(item.Repository, item.Number, PlannerComment.AgentMessage(text, actor, relayed: origin is not null), ct).ConfigureAwait(false);

                if (!posted.Ok)
                {
                    return (PlannerActionOutcome.Refused, $"the message could not be posted: {posted.Describe()}", null);
                }

                item = item with { Comments = item.Comments + 1 };
                sent = " with a message";
            }

            var name = agents.Label.Trim();
            var label = item.Labels.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

            if (!on)
            {
                if (label is null)
                {
                    return (PlannerActionOutcome.Done, "it was not with an agent", null);
                }

                await AuditAsync(AuditAgent, actor, $"{item.Reference}: taken back from the agent", item, new { agent = false }, ct, origin).ConfigureAwait(false);

                var removed = await client.RemoveLabelAsync(item.Repository, item.Number, label.Name, ct).ConfigureAwait(false);

                if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
                {
                    return (PlannerActionOutcome.Refused, removed.Describe(), null);
                }

                var back = item with { Labels = [.. item.Labels.Where(l => !ReferenceEquals(l, label))] };

                if (Statuses.Stage(back.Field(PlannerQueue.StatusField)) != BoardStage.InProgress)
                {
                    return (PlannerActionOutcome.Done, "taken back from the agent", back);
                }

                var (notMoved, ready, moved) = await StageAsync(client, board, back, BoardStage.Ready, forwardOnly: false, ct).ConfigureAwait(false);

                return notMoved is not null
                    ? (PlannerActionOutcome.Refused, $"taken back from the agent, and the Status was not set: {notMoved}", ready)
                    : (PlannerActionOutcome.Done, "taken back from the agent" + Moved(moved), ready);
            }

            var already = label is not null;

            if (!already)
            {
                await AuditAsync(AuditAgent, actor, $"{item.Reference}: handed to an agent", item, new { agent = true }, ct, origin).ConfigureAwait(false);

                var added = await client.AddLabelAsync(item.Repository, item.Number, name, ct).ConfigureAwait(false);

                if (!added.Ok)
                {
                    return (PlannerActionOutcome.Refused, added.Describe(), null);
                }

                item = item with { Labels = [.. item.Labels, new BoardLabel(name, clock.UtcNow)] };
            }

            var what = already && sent.Length > 0 ? "a message for the agent posted" : "handed to an agent" + sent;
            var (refused, started, stageMoved) = await StageAsync(client, board, item, BoardStage.InProgress, forwardOnly: true, ct).ConfigureAwait(false);

            return refused is not null
                ? (PlannerActionOutcome.Refused, $"{what}, and the Status was not set: {refused}", started)
                : (PlannerActionOutcome.Done, what + Moved(stageMoved), started);
        });

    public Task<PlannerActionResult> AssignAsync(string itemId, string login, bool assign, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var item = entry.Item;

            if (kept!.Assignees.FirstOrDefault(a => string.Equals(a, login, StringComparison.OrdinalIgnoreCase)) is not { } account)
            {
                return (PlannerActionOutcome.NotFound, $"'{login}' is not an account the planner assigns to", null);
            }

            await AuditAsync(AuditAssign, actor, assign ? $"{item.Reference} assigned to {account}" : $"{account} taken off {item.Reference}", item,
                new { login = account, assigned = assign }, ct, origin).ConfigureAwait(false);

            var done = assign
                ? await client.AddAssigneeAsync(item.Repository, item.Number, account, ct).ConfigureAwait(false)
                : await client.RemoveAssigneeAsync(item.Repository, item.Number, account, ct).ConfigureAwait(false);

            if (!done.Ok)
            {
                return (PlannerActionOutcome.Refused, done.Describe(), null);
            }

            if (!done.Value)
            {
                return (PlannerActionOutcome.Refused, $"GitHub did not {(assign ? "assign" : "take off")} {account}: the account may not be assigned in {item.Repository}", null);
            }

            var assignees = item.Assignees.Where(a => !string.Equals(a, account, StringComparison.OrdinalIgnoreCase)).ToList();

            if (assign)
            {
                assignees.Add(account);
            }

            var now = item with { Assignees = assignees };

            // Handed to the agent is being worked on: its Job starts on the next poll.
            if (assign && string.Equals(account, botLogin, StringComparison.OrdinalIgnoreCase))
            {
                var (refused, working, moved) = await StageAsync(client, board, now, BoardStage.InProgress, forwardOnly: true, ct).ConfigureAwait(false);

                return refused is not null
                    ? (PlannerActionOutcome.Refused, $"assigned to {account}, and the Status was not set: {refused}", working)
                    : (PlannerActionOutcome.Done, $"assigned to {account}" + Moved(moved), working);
            }

            return (PlannerActionOutcome.Done, assign ? $"assigned to {account}" : $"{account} taken off", now);
        });

    /// <summary>
    /// A new title, a new description, or both (#307); null leaves that one as it is, and an
    /// empty description clears it. Only for an open issue of the board, like every other click.
    /// </summary>
    public Task<PlannerActionResult> EditAsync(string itemId, string? title, string? body, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, _, entry) =>
        {
            var item = entry.Item;
            var newTitle = title?.Trim();

            if (newTitle is null && body is null)
            {
                return (PlannerActionOutcome.NotFound, "nothing to change: give a title, a description or both", null);
            }

            if (newTitle is { } t && (t.Length == 0 || t.Length > MaxTitle || t.Contains('\n', StringComparison.Ordinal)))
            {
                return (PlannerActionOutcome.NotFound, $"a title is one line of 1 to {MaxTitle} characters", null);
            }

            if (body is { Length: > MaxBody })
            {
                return (PlannerActionOutcome.NotFound, $"a description holds at most {MaxBody} characters", null);
            }

            string[] changed = [.. new[] { newTitle is null ? null : "title", body is null ? null : "description" }.OfType<string>()];
            var what = string.Join(" and ", changed);

            await AuditAsync(AuditEdit, actor, $"{item.Reference}: {what} changed", item,
                new { title = newTitle is null ? null : new { from = item.Title, to = newTitle }, description = body is null ? null : new { from = item.Body?.Length ?? 0, to = body.Length } }, ct, origin).ConfigureAwait(false);

            var edited = await client.UpdateIssueAsync(item.Repository, item.Number, newTitle, body, ct).ConfigureAwait(false);

            return edited.Ok
                ? (PlannerActionOutcome.Done, $"{what} changed", item with { Title = newTitle ?? item.Title, Body = body is null ? item.Body : body.Length == 0 ? null : body, UpdatedAt = clock.UtcNow })
                : (PlannerActionOutcome.Refused, edited.Describe(), null);
        });

    /// <summary>
    /// Opens an issue, puts it on the board and sets the fields that were chosen - three requests,
    /// each of which can fail after the one before it worked. The issue is never taken back: what
    /// failed is said, with the issue's number, and the issue is on GitHub to be fixed by hand.
    /// </summary>
    public async Task<PlannerActionResult> OpenIssueAsync(PlannerNewIssue issue, string actor, CancellationToken ct, AuditOrigin? origin = null)
    {
        ArgumentNullException.ThrowIfNull(issue);
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        if (!Enabled)
        {
            return new(PlannerActionOutcome.Off, "the planner is off", PlannerSnapshot.Off);
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var snapshot = kept is { Board: not null } ? kept : await ReadLockedAsync(refresh: false, ct).ConfigureAwait(false);

            if (IncidentStateMachine.IsForbiddenGranter(who))
            {
                return new(PlannerActionOutcome.Forbidden, $"'{who}' may not decide here: what the planner does is a person's click.", snapshot);
            }

            if (snapshot.Board is not { } board)
            {
                return new(PlannerActionOutcome.NotFound, snapshot.Problem ?? "the board could not be read", snapshot);
            }

            var title = issue.Title?.Trim() ?? string.Empty;

            if (title.Length == 0 || title.Length > MaxTitle)
            {
                return new(PlannerActionOutcome.NotFound, $"a title is one line of 1 to {MaxTitle} characters", snapshot);
            }

            if (issue.Body is { Length: > MaxBody })
            {
                return new(PlannerActionOutcome.NotFound, $"a description holds at most {MaxBody} characters", snapshot);
            }

            if (snapshot.NewIssueRepositories.FirstOrDefault(r => string.Equals(r, issue.Repository?.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } repository)
            {
                return new(PlannerActionOutcome.NotFound, $"'{issue.Repository}' is not a repository the planner opens issues in", snapshot);
            }

            string? type = null;

            if (!string.IsNullOrWhiteSpace(issue.Type))
            {
                type = board.Types.FirstOrDefault(t => string.Equals(t, issue.Type.Trim(), StringComparison.OrdinalIgnoreCase));

                if (type is null)
                {
                    return new(PlannerActionOutcome.NotFound, $"'{issue.Type}' is not an issue type of the organisation", snapshot);
                }
            }

            var chosen = new List<(BoardField Field, BoardOption Option)>();

            foreach (var (name, value) in issue.Fields)
            {
                if (board.Field(name) is not { } field
                    || field.Options.FirstOrDefault(o => string.Equals(o.Name, value, StringComparison.OrdinalIgnoreCase)) is not { } option)
                {
                    return new(PlannerActionOutcome.NotFound, $"'{value}' is not an option of a field '{name}' of the board", snapshot);
                }

                chosen.Add((field, option));
            }

            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
            {
                return new(PlannerActionOutcome.Off, "the planner is off", PlannerSnapshot.Off);
            }

            await AuditAsync(AuditCreate, who, $"issue '{title}' opened in {repository}", repository, null, null, null,
                new { title, type, fields = chosen.ToDictionary(c => c.Field.Name, c => c.Option.Name) }, ct, origin).ConfigureAwait(false);

            var body = string.IsNullOrWhiteSpace(issue.Body) ? null : issue.Body;
            var created = await client.CreateIssueAsync(repository, title, body, type, ct).ConfigureAwait(false);

            if (!created.Ok)
            {
                return await RefusedAsync(who, repository, null, null, created.Describe(), snapshot, ct, origin).ConfigureAwait(false);
            }

            var opened = created.Value!;
            var reference = $"{repository}#{opened.Number}";
            var added = await client.AddProjectItemAsync(board.Id, opened.NodeId, ct).ConfigureAwait(false);

            if (!added.Ok)
            {
                return await RefusedAsync(who, repository, opened.Number, opened.Url,
                    $"{reference} was opened, and GitHub would not put it on the board: {added.Describe()}", snapshot, ct, origin).ConfigureAwait(false);
            }

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var failed = new List<string>();

            foreach (var (field, option) in chosen)
            {
                var set = await client.SetProjectFieldAsync(board.Id, added.Value!, field.Id, option.Id, ct).ConfigureAwait(false);

                if (set.Ok)
                {
                    fields[field.Name] = option.Name;
                }
                else
                {
                    failed.Add($"{field.Name} ({set.Describe()})");
                }
            }

            var now = clock.UtcNow;
            var item = new BoardItem(
                added.Value!, opened.NodeId, repository, opened.Number, opened.Title, opened.Url, opened.Type ?? type,
                opened.Author.Login, Open: true, now, now, ClosedAt: null, ParentUrl: null, SubIssues: 0, SubIssuesDone: 0,
                fields, [.. opened.Labels.Select(l => new BoardLabel(l, now))], [], [], body);

            snapshot = kept = Present(board with { Items = [.. board.Items.Where(i => i.ItemId != item.ItemId), item] }, snapshot.ReadAt ?? now, snapshot.Problem);
            patches++;
            Changed?.Invoke();

            await NoteAsync(client, repository, opened.Number, who,
                fields.Count == 0 ? "opened and put on the board" : $"opened and put on the board with {string.Join(", ", fields.Select(f => $"{f.Key} {f.Value}"))}", ct).ConfigureAwait(false);

            if (failed.Count > 0)
            {
                var message = $"{reference} was opened and put on the board; GitHub would not set {string.Join(", ", failed)}";

                logger.LogWarning("The planner opened {Issue} for {Actor}, and some fields were refused: {Detail}", reference, who, message);
                await AuditAsync(AuditRefused, who, message, repository, opened.Number, opened.Url, item.ItemId, new { detail = message }, ct, origin).ConfigureAwait(false);

                return new(PlannerActionOutcome.Refused, message, snapshot, item.ItemId, item);
            }

            return new(PlannerActionOutcome.Done, $"{reference} opened", snapshot, item.ItemId, item);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// What Claude answered for an issue a person asked about: the labels it chose that the
    /// repository has, put on, and its analysis as one comment. Labels are only ever added here,
    /// never taken off, and none but the repository's own - GitHub would create any other.
    /// </summary>
    /// <param name="requestedBy">Who asked: the audit names them, since the agent's account is only the hand.</param>
    public async Task<(bool Done, string Message)> ApplyTriageAsync(
        TriageIssue issue, Hephaisto.Agent.CodeFix.Contract.TriageResult result, IReadOnlyList<GitHubLabel> repositoryLabels, string requestedBy, CancellationToken ct,
        TriageNote? note = null)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(result);

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return (false, "the planner is off");
        }

        var labels = result.Labels
            .Select(l => repositoryLabels.FirstOrDefault(r => string.Equals(r.Name, l?.Trim(), StringComparison.OrdinalIgnoreCase))?.Name)
            .Where(l => l is not null && !string.Equals(l, PlannerQueue.TodayLabel, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(l, PlannerQueue.NotTodayLabel, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(l, PlannerQueue.ActiveLabel, StringComparison.OrdinalIgnoreCase))
            .Select(l => l!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        await AuditAsync(AuditTriaged, requestedBy,
            $"Claude analysed {issue.Repository}#{issue.Number}{(labels.Count > 0 ? $" and labelled it {string.Join(", ", labels)}" : string.Empty)}",
            issue.Repository, issue.Number, issue.Url, null,
            new { attempt = result.AttemptId, labels, cost = result.CostUsd, billing = result.Billing, runner = note?.Runner, limited = note?.Limited ?? false }, ct).ConfigureAwait(false);

        var refused = new List<string>();

        foreach (var label in labels)
        {
            var added = await client.AddLabelAsync(issue.Repository, issue.Number, label, ct).ConfigureAwait(false);

            if (!added.Ok)
            {
                refused.Add($"{label} ({added.Describe()})");
            }
        }

        var comment = await client.CreateCommentAsync(issue.Repository, issue.Number, TriageComment.Render(issue, result, labels, requestedBy, note), ct).ConfigureAwait(false);

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (kept is { Board: { } board } && board.Items.FirstOrDefault(i => string.Equals(i.Repository, issue.Repository, StringComparison.OrdinalIgnoreCase) && i.Number == issue.Number) is { } item)
            {
                var now = clock.UtcNow;
                var on = item.Labels.ToList();
                on.AddRange(labels.Where(l => !refused.Any(r => r.StartsWith(l + " ", StringComparison.Ordinal)) && !on.Any(o => string.Equals(o.Name, l, StringComparison.OrdinalIgnoreCase))).Select(l => new BoardLabel(l, now)));
                var changed = item with { Labels = on, Comments = item.Comments + (comment.Ok ? 1 : 0) };

                kept = Present(board with { Items = [.. board.Items.Select(i => i.ItemId == changed.ItemId ? changed : i)] }, kept.ReadAt ?? now, kept.Problem);
                patches++;
                Changed?.Invoke();
            }
        }
        finally
        {
            gate.Release();
        }

        if (!comment.Ok || refused.Count > 0)
        {
            var message = string.Join("; ", new[]
            {
                refused.Count > 0 ? $"GitHub would not put on {string.Join(", ", refused)}" : null,
                comment.Ok ? null : $"the analysis could not be posted: {comment.Describe()}",
            }.Where(m => m is not null));

            await AuditAsync(AuditRefused, requestedBy, $"{issue.Repository}#{issue.Number}: {message}", issue.Repository, issue.Number, issue.Url, null, new { detail = message }, ct).ConfigureAwait(false);

            return (false, message);
        }

        return (true, labels.Count > 0 ? $"labelled {string.Join(", ", labels)}, and the analysis is on the issue" : "the analysis is on the issue; no label fitted");
    }

    /// <summary>
    /// The newest comment with Claude's analysis of an issue: the newest one that begins with
    /// <see cref="AnalysisMarker"/> AND was written by the agent's own account - anybody can type
    /// the marker. Null when there is none, or when the comments cannot be read.
    /// </summary>
    public async Task<PlannerAnalysis?> AnalysisAsync(string repository, int number, CancellationToken ct)
    {
        if (!Enabled)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return null;
        }

        botLogin ??= await BotLoginAsync(client, ct).ConfigureAwait(false);

        var comments = await client.ListCommentsAsync(repository, number, since: null, etag: null, ct).ConfigureAwait(false);

        if (!comments.Ok || botLogin is null)
        {
            return null;
        }

        return comments.Value!
            .Where(c => c.Body.StartsWith(AnalysisMarker, StringComparison.Ordinal) && string.Equals(c.Author.Login, botLogin, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new PlannerAnalysis(TriageComment.WithoutMarker(c.Body), c.CreatedAt, c.Url))
            .FirstOrDefault();
    }

    /// <summary>
    /// What an issue's comments say for its stage on the today view (rc8): Claude's newest
    /// analysis and the newest check after a rollout. Kept per issue and read again only when
    /// GitHub's <see cref="BoardItem.UpdatedAt"/> moved - a comment moves it - or after
    /// <see cref="ForgetNotes"/>. Null while it was not read; <see cref="IssueNotes.None"/> when
    /// it could not be.
    /// </summary>
    public IssueNotes? Notes(BoardItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        return notes.TryGetValue(item.Reference, out var kept) && kept.UpdatedAt >= item.UpdatedAt ? kept.Notes : null;
    }

    /// <summary>The notes last read for <paramref name="reference"/>, however old (rc9): for pages without the board item.</summary>
    public IssueNotes? NotesOf(string reference) => notes.TryGetValue(reference, out var kept) ? kept.Notes : null;

    /// <summary>Reads <see cref="Notes"/> for the items that have none, one issue after another. True when any was read.</summary>
    public async Task<bool> ReadNotesAsync(IEnumerable<BoardItem> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);

        var read = false;
        var missing = items.Where(i => Notes(i) is null).DistinctBy(i => i.Reference).ToList();

        if (!Enabled || missing.Count == 0)
        {
            return read;
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return read;
        }

        botLogin ??= await BotLoginAsync(client, ct).ConfigureAwait(false);

        foreach (var item in missing)
        {
            var comments = await client.ListCommentsAsync(item.Repository, item.Number, since: null, etag: null, ct).ConfigureAwait(false);

            notes[item.Reference] = (item.UpdatedAt, comments.Ok ? TodayStages.Read(comments.Value!, botLogin) : IssueNotes.None);
            read = true;
        }

        return read;
    }

    /// <summary>Lets <see cref="ReadNotesAsync"/> read an issue's comments again: an analysis was just posted on it.</summary>
    public void ForgetNotes(string reference) => notes.TryRemove(reference, out _);

    /// <summary>An audit row for what the planner starts beside a click on an item: asking Claude.</summary>
    public Task RecordAsync(string type, string actor, string summary, string repository, int number, string? url, object detail, CancellationToken ct, AuditOrigin? origin = null) =>
        AuditAsync(type, actor, summary, repository, number, url, null, detail, ct, origin);

    private async Task<PlannerActionResult> RefusedAsync(string actor, string repository, int? number, string? url, string message, PlannerSnapshot snapshot, CancellationToken ct, AuditOrigin? origin)
    {
        logger.LogWarning("The planner's new issue by {Actor} in {Repository} was refused: {Detail}", actor, repository, message);

        await AuditAsync(AuditRefused, actor, $"{repository}: GitHub refused, {message}", repository, number, url, null, new { detail = message }, ct, origin).ConfigureAwait(false);

        return new(PlannerActionOutcome.Refused, message, snapshot);
    }

    public static string DayWord(PlannerDay day) => day switch
    {
        PlannerDay.Today => "today",
        PlannerDay.NotToday => "not today",
        PlannerDay.Later => "a later day",
        _ => "not decided",
    };

    public static string ScheduleWord(PlannerSchedule schedule) => schedule switch
    {
        PlannerSchedule.Tomorrow => "tomorrow",
        PlannerSchedule.NextWeek => "next week",
        _ => "backlog",
    };

    /// <summary>
    /// Plans an item for a later day - the board's date field set to tomorrow or to next
    /// Monday - or puts it back into the backlog: no day, and Status <c>BacklogStatus</c>. The
    /// two labels of the day come off in every case, and the one of being worked on: what was
    /// decided for today no longer holds.
    /// </summary>
    public Task<PlannerActionResult> ScheduleAsync(string itemId, PlannerSchedule schedule, string actor, CancellationToken ct, AuditOrigin? origin = null) =>
        ActAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var item = entry.Item;
            var planner = options.CurrentValue.Planner;
            var day = PlannerQueue.DayFor(schedule, clock.UtcNow);
            var field = board.DateField(planner.DayField);

            if (day is not null && field is null)
            {
                return (PlannerActionOutcome.NotFound, $"the board has no date field '{planner.DayField}' to plan a later day by", null);
            }

            BoardField? status = null;
            BoardOption? backlog = null;

            if (schedule == PlannerSchedule.Backlog)
            {
                status = board.Field(PlannerQueue.StatusField);
                backlog = status?.Options.FirstOrDefault(o => string.Equals(o.Name, planner.BacklogStatus, StringComparison.OrdinalIgnoreCase));

                if (backlog is null)
                {
                    return (PlannerActionOutcome.NotFound, $"the board's {PlannerQueue.StatusField} has no option '{planner.BacklogStatus}'", null);
                }
            }

            var word = day is { } on ? $"planned for {on.ToString("dddd d MMMM", System.Globalization.CultureInfo.InvariantCulture)}" : "back in the backlog";

            await AuditAsync(AuditSchedule, actor, $"{item.Reference}: {word}", item,
                new { schedule = ScheduleWord(schedule), day = day?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), was = DayWord(entry.Day) }, ct, origin).ConfigureAwait(false);

            var labels = item.Labels.ToList();

            foreach (var present in labels.Where(l => string.Equals(l.Name, PlannerQueue.TodayLabel, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(l.Name, PlannerQueue.NotTodayLabel, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(l.Name, PlannerQueue.ActiveLabel, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var removed = await client.RemoveLabelAsync(item.Repository, item.Number, present.Name, ct).ConfigureAwait(false);

                if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
                {
                    return (PlannerActionOutcome.Refused, removed.Describe(), item with { Labels = labels });
                }

                labels.Remove(present);
            }

            var dates = new Dictionary<string, DateOnly>(item.Dates ?? new Dictionary<string, DateOnly>(), StringComparer.OrdinalIgnoreCase);

            if (day is { } planned)
            {
                var set = await client.SetProjectDateAsync(board.Id, item.ItemId, field!.Id, planned, ct).ConfigureAwait(false);

                if (!set.Ok)
                {
                    return (PlannerActionOutcome.Refused, set.Describe(), item with { Labels = labels });
                }

                dates[field.Name] = planned;

                var (notMoved, ready, toReady) = await StageAsync(client, board, item with { Labels = labels, Dates = dates }, BoardStage.Ready, forwardOnly: true, ct).ConfigureAwait(false);

                return notMoved is not null
                    ? (PlannerActionOutcome.Refused, $"{word}, and the Status was not set: {notMoved}", ready)
                    : (PlannerActionOutcome.Done, word + Moved(toReady), ready);
            }

            var (cleared, after) = await ClearPlannedAsync(client, board, item, ct).ConfigureAwait(false);

            if (cleared is { } refused)
            {
                return (PlannerActionOutcome.Refused, refused, item with { Labels = labels });
            }

            var moved = await client.SetProjectFieldAsync(board.Id, item.ItemId, status!.Id, backlog!.Id, ct).ConfigureAwait(false);

            if (!moved.Ok)
            {
                return (PlannerActionOutcome.Refused, moved.Describe(), item with { Labels = labels, Dates = after });
            }

            var fields = new Dictionary<string, string>(item.Fields, StringComparer.OrdinalIgnoreCase) { [status.Name] = backlog.Name };
            var was = item.Field(status.Name);
            var changedAt = new Dictionary<string, DateTimeOffset>(item.FieldsChangedAt ?? new Dictionary<string, DateTimeOffset>(), StringComparer.OrdinalIgnoreCase) { [status.Name] = clock.UtcNow };

            return (PlannerActionOutcome.Done, string.Equals(was, backlog.Name, StringComparison.OrdinalIgnoreCase) ? word : word + Moved($"Status {was ?? "none"} → {backlog.Name}"),
                item with { Labels = labels, Dates = after, Fields = fields, FieldsChangedAt = changedAt });
        });

    /// <summary>
    /// An issue's comments, oldest first - the first page of a hundred, as GitHub lists them.
    /// Only for an issue on the board. Null when it is not, or when GitHub said no.
    /// </summary>
    public async Task<IReadOnlyList<GitHubComment>?> CommentsAsync(string repository, int number, CancellationToken ct)
    {
        if (!Enabled || OnBoard(repository, number) is null)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return null;
        }

        var comments = await client.ListCommentsAsync(repository, number, since: null, etag: null, ct).ConfigureAwait(false);

        return comments.Ok ? comments.Value : null;
    }

    /// <summary>
    /// A comment on an issue of the board, open or closed, written by a person in the console and
    /// posted by the agent's account - so it ends by saying whose words they are.
    /// </summary>
    public async Task<(PlannerActionOutcome Outcome, string Message, GitHubComment? Comment)> CommentAsync(
        string repository, int number, string body, string actor, CancellationToken ct, AuditOrigin? origin = null)
    {
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        if (!Enabled)
        {
            return (PlannerActionOutcome.Off, "the planner is off", null);
        }

        if (IncidentStateMachine.IsForbiddenGranter(who))
        {
            return (PlannerActionOutcome.Forbidden, $"'{who}' may not write here: a comment from the planner is a person's.", null);
        }

        var text = body?.Trim() ?? string.Empty;

        if (text.Length == 0 || text.Length > MaxComment)
        {
            return (PlannerActionOutcome.NotFound, $"a comment holds 1 to {MaxComment} characters", null);
        }

        if (OnBoard(repository, number) is not { } item)
        {
            return (PlannerActionOutcome.NotFound, $"{repository}#{number} is not on the board", null);
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return (PlannerActionOutcome.Off, "the planner is off", null);
        }

        await AuditAsync(AuditComment, who, $"{item.Reference}: a comment", item, new { length = text.Length }, ct, origin).ConfigureAwait(false);

        // Through the MCP endpoint it is an agent's relay, not a person's comment in the planner:
        // without the marker, a replan never passes it on as somebody's answer.
        var posted = await client.CreateCommentAsync(
            item.Repository,
            item.Number,
            origin is null ? PlannerComment.Body(text, who) : PlannerComment.Relayed(text, origin.ClaimedBy ?? (origin.TokenKind == Mcp.McpTokenOptions.Shared ? null : who)),
            ct).ConfigureAwait(false);

        if (!posted.Ok)
        {
            await AuditAsync(AuditRefused, who, $"{item.Reference}: GitHub refused the comment, {posted.Describe()}", item, new { detail = posted.Describe() }, ct, origin).ConfigureAwait(false);

            return (PlannerActionOutcome.Refused, posted.Describe(), null);
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (kept is { Board: { } board } && board.Items.FirstOrDefault(i => i.ItemId == item.ItemId) is { } current)
            {
                var changed = current with { Comments = current.Comments + 1 };
                kept = Present(board with { Items = [.. board.Items.Select(i => i.ItemId == changed.ItemId ? changed : i)] }, kept.ReadAt ?? clock.UtcNow, kept.Problem);
                patches++;
                Changed?.Invoke();
            }
        }
        finally
        {
            gate.Release();
        }

        return (PlannerActionOutcome.Done, "the comment is on the issue", posted.Value);
    }

    /// <summary>
    /// A person takes a deployment check as working (hephaisto#334): a check said "too early to
    /// tell" or "looks wrong", and the owner decides the change works. Writes the answer the
    /// tracker reads - first line <c>Settled check: works</c> or <c>Startup check: works</c> - as
    /// that person's comment, takes the verify label off for the settled check, and forgets the
    /// issue's notes so the pages read the answer at once.
    /// </summary>
    public async Task<(PlannerActionOutcome Outcome, string Message)> AcceptCheckAsync(Deployments.DeploymentView d, string actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(d);

        if (d.Issues.Count != 1 || d.Issues[0].Split('#') is not [var repository, var digits] || !int.TryParse(digits, out var number))
        {
            return (PlannerActionOutcome.NotFound, $"{d.Repository}@{d.Short} is not for exactly one issue");
        }

        var reference = d.Issues[0];
        var notes = NotesOf(reference);

        if (TodayStages.CheckToAccept(d, notes) is not { } check)
        {
            return (PlannerActionOutcome.NotFound, $"no check of {d.Repository}@{d.Short} waits for a decision");
        }

        var said = check == "settled" ? notes?.Settled?.Result : notes?.Startup?.Result;
        var (outcome, message, _) = await CommentAsync(repository, number, TodayStages.AcceptedCheck(check, d, said), actor, ct).ConfigureAwait(false);

        if (outcome != PlannerActionOutcome.Done)
        {
            return (outcome, message);
        }

        ForgetNotes(reference);

        var label = options.CurrentValue.Deployments.VerifyLabel?.Trim() ?? string.Empty;

        if (check == "settled" && label.Length > 0 && OnBoard(repository, number) is { } item
            && item.Labels.FirstOrDefault(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase)) is { } on)
        {
            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is { } client)
            {
                var removed = await client.RemoveLabelAsync(item.Repository, item.Number, on.Name, ct).ConfigureAwait(false);

                if (!removed.Ok && removed.Outcome != GitHubOutcome.NotFound)
                {
                    return (PlannerActionOutcome.Done, $"the {check} check of {d.Short} is answered works on {reference}; the label '{on.Name}' stayed on: {removed.Describe()}");
                }
            }
        }

        return (PlannerActionOutcome.Done, $"the {check} check of {d.Repository}@{d.Short} is answered works on {reference}");
    }

    /// <summary>
    /// Closes an issue after the weekly review (#312), on the board or not: one comment that says
    /// why - <paramref name="text"/>, signed with the person's name - then the close, as completed.
    /// The comment goes first, so an issue is never closed without its reason; a refusal of the
    /// close after it says that the comment is there and the issue is still open.
    /// </summary>
    /// <param name="issueId">The issue's node id: an issue the board does not hold has no item to go by.</param>
    /// <param name="closeReason">The review's word for why, for the audit row.</param>
    /// <param name="text">The comment without its signature; the caller has made a model's words in it inert.</param>
    public async Task<(PlannerActionOutcome Outcome, string Message)> CloseReviewedAsync(
        string repository, int number, string issueId, string closeReason, string text, string actor, CancellationToken ct, AuditOrigin? origin = null)
    {
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        if (!Enabled)
        {
            return (PlannerActionOutcome.Off, "the planner is off");
        }

        if (IncidentStateMachine.IsForbiddenGranter(who))
        {
            return (PlannerActionOutcome.Forbidden, $"'{who}' may not close here: what the planner does is a person's click.");
        }

        var reference = $"{repository}#{number}";

        if (string.IsNullOrWhiteSpace(issueId))
        {
            return (PlannerActionOutcome.NotFound, $"{reference} has no node id to close it by");
        }

        var body = PlannerComment.Signed(text ?? string.Empty, who);

        if (body.Length > MaxComment)
        {
            return (PlannerActionOutcome.NotFound, $"a comment holds at most {MaxComment} characters");
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return (PlannerActionOutcome.Off, "the planner is off");
        }

        var url = OnBoard(repository, number)?.Url;

        await AuditAsync(AuditClose, who, $"{reference} closed as {closeReason}, from the weekly review", repository, number, url, OnBoard(repository, number)?.ItemId,
            new { reason = closeReason, via = "review" }, ct, origin).ConfigureAwait(false);

        var posted = await client.CreateCommentAsync(repository, number, body, ct).ConfigureAwait(false);

        if (!posted.Ok)
        {
            var refused = $"the comment could not be posted, so it was not closed: {posted.Describe()}";
            await AuditAsync(AuditRefused, who, $"{reference}: GitHub refused, {refused}", repository, number, url, null, new { detail = refused }, ct, origin).ConfigureAwait(false);

            return (PlannerActionOutcome.Refused, refused);
        }

        var closed = await client.CloseIssueAsync(issueId, notPlanned: false, ct).ConfigureAwait(false);

        if (!closed.Ok)
        {
            var refused = $"the comment is on the issue, but GitHub would not close it: {closed.Describe()}";
            await AuditAsync(AuditRefused, who, $"{reference}: GitHub refused, {refused}", repository, number, url, null, new { detail = refused }, ct, origin).ConfigureAwait(false);

            return (PlannerActionOutcome.Refused, refused);
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (kept is { Board: { } board } && OnBoard(repository, number) is { } item)
            {
                var changed = item with { Open = false, ClosedAt = clock.UtcNow, Comments = item.Comments + 1 };
                kept = Present(board with { Items = [.. board.Items.Select(i => i.ItemId == changed.ItemId ? changed : i)] }, kept.ReadAt ?? clock.UtcNow, kept.Problem);
                patches++;
                Changed?.Invoke();
            }
        }
        finally
        {
            gate.Release();
        }

        return (PlannerActionOutcome.Done, "closed as completed, with its reason as a comment");
    }

    /// <summary>The open item of the kept board that is this issue, or null. What a click of the review sets a field on.</summary>
    public BoardItem? OpenItem(string repository, int number) => OnBoard(repository, number) is { Open: true } item ? item : null;

    /// <summary>
    /// The board's issues - open, closed, or both - whose title, description, reference or labels
    /// hold every word of <paramref name="query"/>, whatever the case; the newest first. From the
    /// kept board: no request to GitHub per keystroke.
    /// </summary>
    public IReadOnlyList<BoardItem> Search(string? query, bool? open, int limit = 100)
    {
        if (Kept is not { Board: { } board })
        {
            return [];
        }

        var words = (query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return [.. board.Items
            .Where(i => open is null || i.Open == open)
            .Where(i => words.All(w => Matches(i, w)))
            .OrderByDescending(i => i.CreatedAt)
            .ThenBy(i => i.Repository, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(i => i.Number)
            .Take(limit)];

        static bool Matches(BoardItem item, string word) =>
            item.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
            || item.Reference.Contains(word, StringComparison.OrdinalIgnoreCase)
            || ("#" + item.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Equals(word, StringComparison.OrdinalIgnoreCase)
            || (item.Body?.Contains(word, StringComparison.OrdinalIgnoreCase) ?? false)
            || item.Labels.Any(l => l.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The console's own page of an issue of the board - its issue page (v0.17.0-rc3) - or null
    /// for one the board does not hold. What an issue reference in rendered markdown links to.
    /// </summary>
    public string? DetailHrefFor(string repository, int number) =>
        OnBoard(repository, number) is { } item ? $"./{IssueHref(item.Repository, item.Number)}" : null;

    /// <summary>
    /// The issue page of any issue (v0.17.0-rc3), relative to the console's base: <c>issue/owner/repo/n</c>.
    /// An issue that is not on the board has one too - its agent, pull requests and deployments.
    /// </summary>
    public static string IssueHref(string repository, int number) =>
        $"issue/{string.Join('/', repository.Split('/', 2).Select(Uri.EscapeDataString))}/{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The issue page of <c>owner/repo#n</c>, or null for anything else.</summary>
    public static string? IssueHref(string? reference) =>
        Agents.SessionTitles.ParseIssue(reference) is { } issue ? IssueHref(issue.Repository, issue.Number) : null;

    /// <summary>An item of the kept board by its id, open or closed.</summary>
    /// <summary>The board's item for an issue, open or closed, or null.</summary>
    public BoardItem? ItemFor(string repository, int number) => OnBoard(repository, number);

    public BoardItem? BoardItem(string itemId) => Kept?.Board?.Items.FirstOrDefault(i => i.ItemId == itemId);

    private BoardStatuses Statuses => options.CurrentValue.Planner.BoardStatuses();

    private static string Moved(string? moved) => moved is null ? string.Empty : $"; {moved}";

    /// <summary>
    /// Puts an item in the column that means <paramref name="to"/>: with <paramref name="forwardOnly"/>
    /// only from an earlier stage, never back and never out of a column nobody named. Nothing to
    /// do when the board has no such column. The item as it is now, and the words for the move.
    /// </summary>
    private async Task<(string? Refused, BoardItem Item, string? Moved)> StageAsync(
        IGitHubClient client, Board board, BoardItem item, BoardStage to, bool forwardOnly, CancellationToken ct)
    {
        var statuses = Statuses;

        if (board.Field(PlannerQueue.StatusField) is not { } field
            || statuses.Name(to) is not { } name
            || field.Options.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } option)
        {
            return (null, item, null);
        }

        var before = item.Field(field.Name);
        var from = statuses.Stage(before);

        if (from == to || (forwardOnly && !BoardStatuses.MovesForward(from, to)))
        {
            return (null, item, null);
        }

        var set = await client.SetProjectFieldAsync(board.Id, item.ItemId, field.Id, option.Id, ct).ConfigureAwait(false);

        if (!set.Ok)
        {
            return (set.Describe(), item, null);
        }

        var fields = new Dictionary<string, string>(item.Fields, StringComparer.OrdinalIgnoreCase) { [field.Name] = option.Name };
        var changedAt = new Dictionary<string, DateTimeOffset>(item.FieldsChangedAt ?? new Dictionary<string, DateTimeOffset>(), StringComparer.OrdinalIgnoreCase) { [field.Name] = clock.UtcNow };

        return (null, item with { Fields = fields, FieldsChangedAt = changedAt }, $"Status {before ?? "none"} → {option.Name}");
    }

    /// <summary>
    /// A line on the issue's activity comment (<see cref="PlannerActivity"/>), for a click or a move
    /// of the board's rules. Null when it was written or the comment is off; otherwise why not -
    /// the click itself stands, the line is its record on GitHub.
    /// </summary>
    private async Task<string?> NoteAsync(IGitHubClient client, string repository, int number, string who, string what, CancellationToken ct)
    {
        if (!options.CurrentValue.Planner.ActivityComment)
        {
            return null;
        }

        var key = $"{repository}#{number}";
        var line = PlannerActivity.Line(clock.UtcNow, who, what);

        try
        {
            if (!activity.TryGetValue(key, out var known))
            {
                botLogin ??= await BotLoginAsync(client, ct).ConfigureAwait(false);
                var comments = await client.ListCommentsAsync(repository, number, since: null, etag: null, ct).ConfigureAwait(false);

                if (!comments.Ok)
                {
                    return $"its comments could not be read: {comments.Describe()}";
                }

                if (botLogin is not null && comments.Value!
                        .Where(c => c.Body.StartsWith(PlannerActivity.Marker, StringComparison.Ordinal) && string.Equals(c.Author.Login, botLogin, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(c => c.CreatedAt)
                        .LastOrDefault() is { } found)
                {
                    known = (found.Id, found.Body);
                }
            }

            if (known.Id != 0)
            {
                var body = PlannerActivity.Append(known.Body, line);
                var updated = await client.UpdateCommentAsync(repository, known.Id, body, ct).ConfigureAwait(false);

                if (updated.Ok)
                {
                    activity[key] = (known.Id, body);
                    await TouchAsync(repository, number, updated.Value?.UpdatedAt ?? clock.UtcNow, ct).ConfigureAwait(false);
                    return null;
                }

                activity.TryRemove(key, out _);

                // Somebody deleted it: the line starts a new one.
                if (updated.Outcome != GitHubOutcome.NotFound)
                {
                    return updated.Describe();
                }
            }

            var fresh = PlannerActivity.Append(null, line);
            var created = await client.CreateCommentAsync(repository, number, fresh, ct).ConfigureAwait(false);

            if (!created.Ok)
            {
                return created.Describe();
            }

            activity[key] = (created.Value!.Id, fresh);
            await TouchAsync(repository, number, created.Value.UpdatedAt, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The activity line on {Issue} could not be written", key);
            return ex.Message;
        }
    }

    /// <summary>
    /// Tells the weekly review (#312) that Hephaisto itself just wrote on the issue, so the
    /// <c>updated_at</c> that write leaves is not taken for news about the issue. Nothing without
    /// a review store.
    /// </summary>
    private async Task TouchAsync(string repository, int number, DateTimeOffset at, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<Review.IReviewStore>() is { } store)
        {
            await store.TouchAsync(repository, number, at, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A line on an issue's activity comment for what was decided elsewhere - the weekly review's
    /// clicks (#312). On the board or not; the issue only has to be one the token may comment on.
    /// </summary>
    public async Task<string?> NoteAsync(string repository, int number, string actor, string what, CancellationToken ct)
    {
        if (!Enabled)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();

        return scope.ServiceProvider.GetService<IGitHubClient>() is { } client
            ? await NoteAsync(client, repository, number, actor, what, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Puts an issue the weekly review sorted as work (#312) where work is: on the board when it
    /// is not, in <paramref name="to"/> when it stands earlier, and with <paramref name="priority"/>
    /// when one is given and the board has it as an option. A line on the issue says it, under the
    /// person's name. The words for what was done.
    /// </summary>
    /// <param name="issueId">The issue's node id: what an issue not on the board is added by.</param>
    public async Task<(PlannerActionOutcome Outcome, string Message)> TrackAsync(
        string repository, int number, string issueId, BoardStage to, string? priority, string actor, string decided, CancellationToken ct, AuditOrigin? origin = null)
    {
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        if (!Enabled)
        {
            return (PlannerActionOutcome.Off, "the planner is off");
        }

        if (IncidentStateMachine.IsForbiddenGranter(who))
        {
            return (PlannerActionOutcome.Forbidden, $"'{who}' may not decide here: what the planner does is a person's click.");
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var snapshot = kept is { Board: not null } ? kept : await ReadLockedAsync(refresh: false, ct).ConfigureAwait(false);

            if (snapshot.Board is not { } board)
            {
                return (PlannerActionOutcome.NotFound, snapshot.Problem ?? "the board could not be read");
            }

            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
            {
                return (PlannerActionOutcome.Off, "the planner is off");
            }

            var reference = $"{repository}#{number}";
            var item = OnBoard(repository, number);
            var words = new List<string> { decided };

            if (item is { Open: false })
            {
                return (PlannerActionOutcome.NotFound, $"{reference} is closed");
            }

            await AuditAsync(AuditField, who, $"{reference}: {decided}, to {Statuses.Name(to)}", repository, number, item?.Url, item?.ItemId,
                new { to = Statuses.Name(to), priority, added = item is null }, ct, origin).ConfigureAwait(false);

            if (item is null)
            {
                if (string.IsNullOrWhiteSpace(issueId))
                {
                    return (PlannerActionOutcome.NotFound, $"{reference} has no node id to put it on the board by");
                }

                var added = await client.AddProjectItemAsync(board.Id, issueId, ct).ConfigureAwait(false);

                if (!added.Ok)
                {
                    return await TrackRefusedAsync(who, repository, number, $"GitHub would not put it on the board: {added.Describe()}", ct, origin).ConfigureAwait(false);
                }

                var now = clock.UtcNow;
                item = new BoardItem(added.Value!, issueId, repository, number, reference, $"https://github.com/{repository}/issues/{number}", null, string.Empty,
                    Open: true, now, now, ClosedAt: null, ParentUrl: null, SubIssues: 0, SubIssuesDone: 0,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), [], [], []);
                words.Add("put on the board");
            }

            var (refused, staged, moved) = await StageAsync(client, board, item, to, forwardOnly: true, ct).ConfigureAwait(false);

            if (refused is not null)
            {
                return await TrackRefusedAsync(who, repository, number, $"the Status was not set: {refused}", ct, origin).ConfigureAwait(false);
            }

            if (moved is not null)
            {
                words.Add(moved);
            }

            item = staged;

            var priorityField = board.Field(PlannerQueue.PriorityField);
            var priorityOption = priority is null ? null : priorityField?.Options.FirstOrDefault(o => string.Equals(o.Name, priority, StringComparison.OrdinalIgnoreCase));

            if (priority is not null && priorityOption is null)
            {
                words.Add(priorityField is null ? "the board has no Priority to set" : $"Priority {priority} is not an option of the board, so none was set");
            }
            else if (priority is not null && string.Equals(item.Field(priorityField!.Name), priorityOption!.Name, StringComparison.OrdinalIgnoreCase))
            {
                words.Add($"Priority is {priorityOption.Name} already");
            }

            if (priorityOption is { } option && priorityField is { } field && !string.Equals(item.Field(field.Name), option.Name, StringComparison.OrdinalIgnoreCase))
            {
                var set = await client.SetProjectFieldAsync(board.Id, item.ItemId, field.Id, option.Id, ct).ConfigureAwait(false);

                if (!set.Ok)
                {
                    return await TrackRefusedAsync(who, repository, number, $"Priority {option.Name} was not set: {set.Describe()}", ct, origin).ConfigureAwait(false);
                }

                words.Add($"Priority {option.Name}");
                item = item with { Fields = new Dictionary<string, string>(item.Fields, StringComparer.OrdinalIgnoreCase) { [field.Name] = option.Name } };
            }

            var message = string.Join("; ", words);

            if (await NoteAsync(client, repository, number, who, message, ct).ConfigureAwait(false) is { } notNoted)
            {
                message += $" (the line on the issue could not be written: {notNoted})";
            }

            var changed = item;
            kept = Present(board with { Items = [.. board.Items.Where(i => i.ItemId != changed.ItemId), changed] }, snapshot.ReadAt ?? clock.UtcNow, snapshot.Problem);
            patches++;
            Changed?.Invoke();

            return (PlannerActionOutcome.Done, message);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(PlannerActionOutcome, string)> TrackRefusedAsync(string who, string repository, int number, string message, CancellationToken ct, AuditOrigin? origin)
    {
        logger.LogWarning("The review's click by {Actor} on {Repository}#{Number} was refused: {Detail}", who, repository, number, message);
        await AuditAsync(AuditRefused, who, $"{repository}#{number}: GitHub refused, {message}", repository, number, null, null, new { detail = message }, ct, origin).ConfigureAwait(false);

        return (PlannerActionOutcome.Refused, message);
    }

    /// <summary>
    /// The board's rules, once (<see cref="BoardFlow"/>): every move GitHub's facts ask for on the
    /// kept board, each with a line on the issue and an audit row under <see cref="RulesActor"/>.
    /// Only with <c>github.planner.keepStatus</c>. How many items were moved.
    /// </summary>
    public async Task<int> KeepStatusAsync(CancellationToken ct)
    {
        var planner = options.CurrentValue.Planner;

        if (!Enabled || !planner.KeepStatus)
        {
            return 0;
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (kept is not { Board: { } board } snapshot)
            {
                return 0;
            }

            var at = clock.UtcNow;

            foreach (var stale in ruled.Where(r => at - r.Value.At > RuledFor).Select(r => r.Key).ToList())
            {
                ruled.Remove(stale);
            }

            var moves = BoardFlow.Moves(board, Statuses, planner.RequiredFields, botLogin, at)
                .Where(m => !(ruled.TryGetValue(m.Item.ItemId, out var done) && done.To == m.To))
                .ToList();

            if (moves.Count == 0)
            {
                return 0;
            }

            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
            {
                return 0;
            }

            var changed = new Dictionary<string, BoardItem>();

            foreach (var move in moves)
            {
                var (refused, item, moved) = await StageAsync(client, board, move.Item, move.To, forwardOnly: false, ct).ConfigureAwait(false);

                if (refused is not null)
                {
                    logger.LogWarning("The board's rules could not move {Issue} to {Stage}: {Detail}", move.Item.Reference, move.To, refused);
                    await AuditAsync(AuditRefused, RulesActor, $"{move.Item.Reference}: GitHub refused, {refused}", move.Item, new { detail = refused, to = move.To.ToString() }, ct).ConfigureAwait(false);

                    // A token that may not write fails every one of them: once is enough.
                    break;
                }

                if (moved is null)
                {
                    continue;
                }

                ruled[item.ItemId] = (move.To, at);
                var what = $"{moved}: {move.Why}";
                await AuditAsync(AuditStatus, RulesActor, $"{move.Item.Reference}: {what}", move.Item, new { from = move.From.ToString(), to = move.To.ToString(), why = move.Why }, ct).ConfigureAwait(false);

                // A closed issue's move to Done is the close's echo: a line on it would only
                // notify its watchers of what they were told when it closed.
                if (item.Open)
                {
                    await NoteAsync(client, item.Repository, item.Number, RulesActor, what, ct).ConfigureAwait(false);
                }

                changed[item.ItemId] = item;
            }

            if (changed.Count > 0)
            {
                kept = Present(board with { Items = [.. board.Items.Select(i => changed.TryGetValue(i.ItemId, out var now) ? now : i)] }, snapshot.ReadAt ?? clock.UtcNow, snapshot.Problem);
                patches++;
                Changed?.Invoke();
            }

            return changed.Count;
        }
        finally
        {
            gate.Release();
        }
    }

    private BoardItem? OnBoard(string repository, int number) =>
        kept?.Board?.Items.FirstOrDefault(i => string.Equals(i.Repository, repository?.Trim(), StringComparison.OrdinalIgnoreCase) && i.Number == number);

    /// <summary>Empties the board's day field on an item that has one. A message when GitHub said no.</summary>
    private async Task<(string? Refused, IReadOnlyDictionary<string, DateOnly>? Dates)> ClearPlannedAsync(IGitHubClient client, Board board, BoardItem item, CancellationToken ct)
    {
        if (board.DateField(options.CurrentValue.Planner.DayField) is not { } field || item.Date(field.Name) is null)
        {
            return (null, item.Dates);
        }

        var cleared = await client.SetProjectDateAsync(board.Id, item.ItemId, field.Id, null, ct).ConfigureAwait(false);

        if (!cleared.Ok)
        {
            return (cleared.Describe(), item.Dates);
        }

        var dates = new Dictionary<string, DateOnly>(item.Dates!, StringComparer.OrdinalIgnoreCase);
        dates.Remove(field.Name);

        return (null, dates);
    }

    /// <summary>
    /// One click: who, on what, and then <paramref name="act"/>, which answers with the outcome,
    /// a sentence, and the item as it is now when something of it changed - also after a refusal
    /// halfway, when a label came off and the next one did not go on.
    /// </summary>
    private Task<PlannerActionResult> ActAsync(
        string itemId,
        string actor,
        AuditOrigin? origin,
        CancellationToken ct,
        Func<IGitHubClient, Board, PlannerEntry, Task<(PlannerActionOutcome Outcome, string Message, BoardItem? Changed)>> act) =>
        ActManyAsync(itemId, actor, origin, ct, async (client, board, entry) =>
        {
            var (outcome, message, changed) = await act(client, board, entry).ConfigureAwait(false);

            return (outcome, message, changed is null ? [] : [changed]);
        });

    /// <summary>One click that may change more than its own item: starting work on one stops it on another.</summary>
    private async Task<PlannerActionResult> ActManyAsync(
        string itemId,
        string actor,
        AuditOrigin? origin,
        CancellationToken ct,
        Func<IGitHubClient, Board, PlannerEntry, Task<(PlannerActionOutcome Outcome, string Message, IReadOnlyList<BoardItem> Changed)>> act)
    {
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        if (!Enabled)
        {
            return new(PlannerActionOutcome.Off, "the planner is off", PlannerSnapshot.Off);
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // A click acts on the board the person is looking at, however long they looked: a
            // read here would cost seconds before every click of a slow walk, and could hand
            // back a replica that has not heard of the click before. Only with nothing kept at
            // all - the API, on a fresh process - is the board read first.
            var snapshot = kept is { Board: not null } ? kept : await ReadLockedAsync(refresh: false, ct).ConfigureAwait(false);

            if (IncidentStateMachine.IsForbiddenGranter(who))
            {
                return new(PlannerActionOutcome.Forbidden, $"'{who}' may not decide here: what the planner does is a person's click.", snapshot);
            }

            if (snapshot.Board is not { } board || snapshot.Entry(itemId) is not { } entry)
            {
                return new(PlannerActionOutcome.NotFound, "that item is not among the board's open issues", snapshot);
            }

            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
            {
                return new(PlannerActionOutcome.Off, "the planner is off", PlannerSnapshot.Off);
            }

            var (outcome, message, changed) = await act(client, board, entry).ConfigureAwait(false);

            if (outcome == PlannerActionOutcome.Done && await NoteAsync(client, entry.Item.Repository, entry.Item.Number, who, message, ct).ConfigureAwait(false) is { } notNoted)
            {
                message += $" (the line on the issue could not be written: {notNoted})";
            }

            if (changed.Count > 0)
            {
                var byId = changed.GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.Last());

                snapshot = kept = Present(
                    board with { Items = [.. board.Items.Select(i => byId.TryGetValue(i.ItemId, out var now) ? now : i)] },
                    snapshot.ReadAt ?? clock.UtcNow,
                    snapshot.Problem);

                patches++;
                Changed?.Invoke();
            }

            if (outcome == PlannerActionOutcome.Refused)
            {
                logger.LogWarning("The planner's click by {Actor} on {Item} was refused: {Detail}", who, entry.Item.Reference, message);

                await AuditAsync(AuditRefused, who, $"{entry.Item.Reference}: GitHub refused, {message}", entry.Item, new { detail = message }, ct, origin).ConfigureAwait(false);
            }

            return new(outcome, message, snapshot);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the board ahead of anybody looking, for <see cref="PlannerWarmer"/>. With nothing kept
    /// yet it reads under the gate, so a page opened meanwhile waits for this read instead of
    /// starting a second one; after that it fetches without the gate and keeps what it fetched
    /// only if no click changed the kept board in the meantime.
    /// </summary>
    public async Task WarmAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            return;
        }

        long before;

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (kept is not { Board: not null })
            {
                await ReadLockedAsync(refresh: true, ct).ConfigureAwait(false);
                return;
            }

            before = patches;
        }
        finally
        {
            gate.Release();
        }

        var at = clock.UtcNow;
        var (read, login) = await FetchAsync(ct).ConfigureAwait(false);

        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (patches != before)
            {
                logger.LogDebug("A click changed the planner's board during a warm read; the read is dropped and the next one is the retry.");
                return;
            }

            Keep(read, login, at);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PlannerSnapshot> ReadLockedAsync(bool refresh, CancellationToken ct)
    {
        var now = clock.UtcNow;

        if (!refresh && kept is { ReadAt: { } at, Problem: null } && now - at < KeepFor)
        {
            return kept;
        }

        var (read, login) = await FetchAsync(ct).ConfigureAwait(false);

        return Keep(read, login, now);
    }

    /// <summary>One read of the board from GitHub. Touches nothing kept, so it may run outside the gate. Null when there is no client.</summary>
    private async Task<(GitHubResult<Board>? Read, string? Login)> FetchAsync(CancellationToken ct)
    {
        var planner = options.CurrentValue.Planner;

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return (null, null);
        }

        var login = botLogin ?? await BotLoginAsync(client, ct).ConfigureAwait(false);
        var read = await client.GetProjectAsync(planner.Owner.Trim(), planner.Number, ct).ConfigureAwait(false);

        return (read, login);
    }

    /// <summary>Makes a read the kept board. Under the gate.</summary>
    private PlannerSnapshot Keep(GitHubResult<Board>? fetched, string? login, DateTimeOffset readAt)
    {
        if (fetched is not { } read)
        {
            return PlannerSnapshot.Off;
        }

        botLogin ??= login;

        if (!read.Ok)
        {
            var planner = options.CurrentValue.Planner;
            var problem = read.Outcome == GitHubOutcome.NotFound
                ? $"GitHub knows no project {planner.Number} of the organisation {planner.Owner}, or the token may not see it ({read.Detail})"
                : read.Describe();

            logger.LogWarning("The planner could not read {Owner}/projects/{Number}: {Problem}", planner.Owner, planner.Number, problem);

            // The last good board stays, and says that it is old.
            return kept = kept is { Board: not null }
                ? kept with { Problem = problem }
                : new PlannerSnapshot(PlannerState.Unreadable, problem, null, null, [], [], [], [], botLogin);
        }

        kept = Present(read.Value!, readAt, problem: null);
        Changed?.Invoke();

        return kept;
    }

    private PlannerSnapshot Present(Board board, DateTimeOffset readAt, string? problem)
    {
        var planner = options.CurrentValue.Planner;
        var now = clock.UtcNow;
        // The deployment tracker writes through this service, so it is asked for here and not taken in the constructor.
        using var scope = scopes.CreateScope();
        var deployments = scope.ServiceProvider.GetService<Deployments.DeploymentTracker>();
        var entries = PlannerQueue.Build(
            board,
            new PlannerRules(planner.RequiredFields, TimeSpan.FromDays(planner.StaleAfterDays), planner.DayField,
                deployments is { Enabled: true } ? deployments.Deploying : null),
            now);

        var assignees = new[] { botLogin }
            .Concat(planner.Assignees)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Where a new issue goes: the configured repositories first - the first of them is the
        // default - then the board's own, the one with the most issues first.
        var repositories = planner.Repositories
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Concat(board.Items
                .GroupBy(i => i.Repository, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PlannerSnapshot(
            PlannerState.Read, problem, readAt, board, entries, PlannerQueue.Group(board, entries), PlannerQueue.ClosedToday(board, now), assignees, botLogin, repositories);
    }

    /// <summary>The account the token belongs to, unless the configuration names another: the one "assign to Hephaisto" means.</summary>
    private async Task<string?> BotLoginAsync(IGitHubClient client, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.CurrentValue.BotLogin))
        {
            return options.CurrentValue.BotLogin.Trim();
        }

        var user = await client.GetAuthenticatedUserAsync(ct).ConfigureAwait(false);

        return user.Ok ? user.Value!.Login : null;
    }

    private Task AuditAsync(string type, string actor, string summary, BoardItem item, object detail, CancellationToken ct, AuditOrigin? origin = null) =>
        AuditAsync(type, actor, summary, item.Repository, item.Number, item.Url, item.ItemId, detail, ct, origin);

    /// <param name="origin">Where the change came from when it was not the console: an agent through the MCP endpoint (#307).</param>
    private async Task AuditAsync(string type, string actor, string summary, string repository, int? number, string? url, string? itemId, object detail, CancellationToken ct, AuditOrigin? origin = null)
    {
        await using var scope = scopes.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IAuditRepository>().AppendAsync(
            new AuditEvent
            {
                At = clock.UtcNow,
                Type = type,
                Actor = actor,
                Summary = summary,
                Detail = AuditOrigin.Attach(JsonSerializer.Serialize(
                    new { repository, number, url, item = itemId, change = detail }, AuditJson), origin),
                TraceId = System.Diagnostics.Activity.Current?.TraceId.ToString(),
                SpanId = System.Diagnostics.Activity.Current?.SpanId.ToString(),
            },
            ct).ConfigureAwait(false);
    }
}
