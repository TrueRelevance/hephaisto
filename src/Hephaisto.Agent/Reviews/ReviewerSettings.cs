using Microsoft.EntityFrameworkCore;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Persistence;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Reviews;

/// <summary>Who reviews pull requests (#343): the reviewer's model and a second opinion's, as set in the console.</summary>
/// <param name="Model">null: the coder's own model, in a Job.</param>
/// <param name="SecondModel">null: no second opinion. It reviews a pull request's first round only (rc26).</param>
public sealed record ReviewerChoice(string? Model, string? SecondModel, string? ChangedBy = null, DateTimeOffset? ChangedAt = null)
{
    public static readonly ReviewerChoice Default = new(null, null);
}

public interface IReviewerSettings
{
    /// <summary>The choice as last read or set; <see cref="ReviewerChoice.Default"/> before the first read.</summary>
    ReviewerChoice Current { get; }

    /// <summary>Reads the choice again from where it is kept.</summary>
    Task<ReviewerChoice> ReadAsync(CancellationToken ct);

    Task<ReviewerChoice> SetAsync(string? model, string? secondModel, string actor, CancellationToken ct);
}

/// <summary>The choice in the <c>reviewer_setting</c> row. A read that fails keeps what was read before.</summary>
public sealed class EfReviewerSettings(IServiceScopeFactory scopes, IClock clock, ILogger<EfReviewerSettings> logger) : IReviewerSettings
{
    public ReviewerChoice Current { get; private set; } = ReviewerChoice.Default;

    public async Task<ReviewerChoice> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();
            var row = await db.ReviewerSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == ReviewerSettingRow.SingletonId, ct).ConfigureAwait(false);
            Current = row is null ? ReviewerChoice.Default : new ReviewerChoice(row.Model, row.SecondModel, row.ChangedBy, row.ChangedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The reviewer setting could not be read; the last one read stays.");
        }

        return Current;
    }

    public async Task<ReviewerChoice> SetAsync(string? model, string? secondModel, string actor, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();
        var row = await db.ReviewerSettings.FirstOrDefaultAsync(r => r.Id == ReviewerSettingRow.SingletonId, ct).ConfigureAwait(false);

        if (row is null)
        {
            row = new ReviewerSettingRow();
            db.ReviewerSettings.Add(row);
        }

        row.Model = model;
        row.SecondModel = secondModel;
        row.ChangedBy = actor;
        row.ChangedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        Current = new ReviewerChoice(model, secondModel, actor, row.ChangedAt);
        return Current;
    }
}

/// <summary>What a choice means: which model reviews, where, and under which name. Pure.</summary>
public static class ReviewerModels
{
    /// <summary>The coder's own model: whatever <c>codeFix.model</c> names, in a Job.</summary>
    public static readonly ReviewerModelOption CoderDefault = new() { Id = string.Empty, Label = "Claude (the coder's model)" };

    /// <summary>The model an id names: an offered one, else one by that id; the coder's for none.</summary>
    public static ReviewerModelOption Resolve(string? id, GitHubPullRequestReviewOptions o)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return CoderDefault;
        }

        return o.OfferedModels().FirstOrDefault(m => string.Equals(m.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? new ReviewerModelOption { Id = id.Trim() };
    }

    /// <summary>Why a choice cannot be kept, or null: only offered models, and no second opinion by the reviewer's own model.</summary>
    public static string? Problem(string? model, string? secondModel, GitHubPullRequestReviewOptions o)
    {
        bool Offered(string id) => o.OfferedModels().Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(model) && !Offered(model.Trim()))
        {
            return $"{model} is not among the offered models";
        }

        if (!string.IsNullOrWhiteSpace(secondModel) && !Offered(secondModel.Trim()))
        {
            return $"{secondModel} is not among the offered models";
        }

        return !string.IsNullOrWhiteSpace(secondModel) && string.Equals(model?.Trim(), secondModel.Trim(), StringComparison.OrdinalIgnoreCase)
            ? "the second opinion is a different model from the reviewer's"
            : null;
    }

    public static string? Normalise(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();
}
