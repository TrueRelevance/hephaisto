using Hephaisto.Agent.Health;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.Components;
using Hephaisto.Agent.Demo;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Investigations.Jobs;
using Microsoft.Extensions.AI;
using Hephaisto.Agent.Kubernetes;
using Hephaisto.Agent.Llm;
using Hephaisto.Agent.Mcp;
using Hephaisto.Agent.Notifications;
using Hephaisto.Agent.Notifications.TeamsBot;
using Hephaisto.Agent.Persistence;
using Hephaisto.Agent.Pipeline;
using Hephaisto.Agent.Safety;
using Hephaisto.Agent.Web;
using Hephaisto.ServiceDefaults;

// The composition root. Each stream contributes one AddXxx extension method rather than
// editing this file, so the whole wiring stays one readable page - which matters, because
// "what is actually switched on in this process" is a security question here, not a
// stylistic one.

var builder = WebApplication.CreateBuilder(args);

// Telemetry, health and resilience. Deliberately unconditional: there is no dev flag that
// turns observability off, because the agent's product IS telemetry and being blind in
// development is how you ship an agent that is blind in production.
builder.AddServiceDefaults();

builder.Services.AddHephaistoPersistence(builder.Configuration);
builder.Services.AddHephaistoKubernetes(builder.Configuration);

// The kill switch, before anything that consults it. Three independent arms - the env var,
// the projected ConfigMap and the database row - and the most restrictive one wins. This is
// registered here rather than inside the pipeline because the executor, the investigation
// coordinator and the UI all have to agree on one answer.
builder.Services.AddHephaistoSafety(builder.Configuration);

// Order matters here. The pipeline registers the real ISignalSink; AddHephaistoWeb
// registers a logging no-op with TryAdd so the webhook route is exercisable before ingest
// exists. Registering the pipeline first makes that TryAdd a no-op. The other order also
// happens to work, but only by accident of last-registration-wins - and a signal sink that
// silently drops everything is exactly the bug you would not notice.
builder.Services.AddHephaistoLlm(builder.Configuration);
builder.Services.AddHephaistoPipeline(builder.Configuration);
builder.Services.AddHephaistoNotifications(builder.Configuration);

// The code-fix stage (v0.9.0): after notifications, whose outbox it enlists into, and before the
// web layer, whose endpoints call it. Registered always; inert unless CodeFix:Mode is raised.
builder.Services.AddHephaistoCodeFix(builder.Configuration);

// GitHub issues as work (v0.14.0). Off unless GitHub:Enabled; then one poller asks GitHub which
// issues are assigned to the agent's account, in the listed repositories and nowhere else.
builder.Services.AddHephaistoGitHub(builder.Configuration);

// Investigation in a Job (v0.12.0 F5). Registered always so the executor can be reported; every
// default resolves to in-process, which is exactly v0.11.
builder.Services.AddHephaistoInvestigationJob(builder.Configuration);

// The health page's headline numbers (v0.16.0), read through grafana-mcp. Inert without tiles.
builder.Services.AddHephaistoHealth(builder.Configuration);
builder.Services.AddHephaistoWeb();

// OIDC (#110). Off unless Auth:Enabled, because the eval harness, a developer running
// `dotnet run` and every install predating this have no IdP to point at.
builder.Services.AddHephaistoAuth(builder.Configuration);

// The Teams bot's buttons that act (#124). Off unless Notifications:TeamsBot:Actions:Enabled; its
// own Bot Framework scheme and its own port, and nothing about the console's authentication changes.
builder.Services.AddHephaistoTeamsBotActions(builder.Configuration);

// The MCP endpoint (#157). Off unless Mcp:Enabled; its own port, its own token scheme, and a fixed
// list of tools that never approves, re-arms or sets a mode.
builder.Services.AddHephaistoMcp(builder.Configuration);

// The demo seed. Inert unless Demo:Seed is set, and refuses on a database that already holds
// an incident - so it ships in the image without being a thing a real install can trip over.
builder.Services.AddHephaistoDemo(builder.Configuration);

// The bridge between the two streams: the Kubernetes layer builds its read-only tools, the
// investigation loop consumes IEnumerable<AIFunction> without knowing where they came from.
// Registering them individually is what lets the runner stay ignorant of Kubernetes entirely
// - and is why nothing in the investigation layer can hold a mutating handle.
builder.Services.AddSingleton<IEnumerable<AIFunction>>(sp =>
    sp.GetRequiredService<KubernetesReadTools>().CreateFunctions());

// Replaces the escalate-only placeholder registered by AddHephaistoPipeline.
builder.Services.AddScoped<IIncidentInvestigator, InvestigationCoordinator>();

// The viewer's time zone, one per circuit (v0.16.0-rc8).
builder.Services.AddScoped<Hephaisto.Agent.Components.ViewerZone>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

// Before anything serves a request. The tables have to exist before the first webhook
// arrives, and an agent that cannot persist must not pretend to be healthy - see
// MigrateHephaistoDatabaseAsync for why this fails fast rather than degrading.
await app.PrepareDatabaseAsync();

// MapStaticAssets, not UseStaticFiles. It fingerprints app.css and app.js at build time and
// serves them immutable, so a released fix to either actually reaches a browser that already
// has the old one cached. With UseStaticFiles the URLs never change, and a console left open
// on a wall keeps running last release's stylesheet and last release's scripts indefinitely -
// which is how a fix to the reconnect overlay would ship and then not apply to the one page
// that most needed it.
// First, before anything reads the scheme: behind a TLS-terminating ingress the OIDC redirect URI
// and the Secure flag on the sign-in cookies are both derived from it. See WebOptions.
if (app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Hephaisto.Agent.Options.WebOptions>>().Value.TrustForwardedHeaders)
{
    var forwarded = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
    };

    // The ingress's address is not known in advance (a DaemonSet on hostNetwork, per node), so no
    // allowlist of proxies is possible; the option being opt-in is the control.
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    app.UseForwardedHeaders(forwarded);
}

// On the Teams actions port, only the one route answers - before anything else can.
app.UseTeamsBotActionsPort();

// On the MCP port, only /mcp answers; /mcp answers nowhere else.
app.UseMcpPort();

// On GitHub's webhook port (#250), only POST /github/webhook answers; it answers nowhere else.
app.UseGitHubWebhookPort();

// On the investigator port (v0.12.0 F5), only /investigate answers; /investigate answers nowhere else.
app.UseInvestigatorPort();

app.MapStaticAssets();
app.UseAntiforgery();

app.MapDefaultEndpoints();
// Order is load-bearing: authentication before authorization, and both before the endpoints
// that carry the policies.
app.UseAuthentication();
app.UseAuthorization();

app.MapHephaistoEndpoints();
app.MapHephaistoMcp();
app.MapInvestigatorEndpoint();

app.MapHephaistoConsolePages();

await app.RunAsync();
