using System.Diagnostics;
using OpenTelemetry;

namespace WebApi.Observability;

internal sealed class NpgsqlTraceSanitizer : BaseProcessor<Activity>
{
    // Activity events cannot be edited after AddException. Supply safe values before
    // the runtime fills in the provider message and exception.ToString().
    private readonly ActivityListener _listener = new()
    {
        ShouldListenTo = source => source.Name == "Npgsql",
        ExceptionRecorder = static (Activity _, Exception exception, ref TagList tags) =>
        {
            tags = new TagList
            {
                { "exception.type", exception.GetType().FullName },
                { "exception.message", "Database operation failed." },
                { "exception.stacktrace", "[redacted]" }
            };
        }
    };

    public NpgsqlTraceSanitizer() => ActivitySource.AddActivityListener(_listener);

    public override void OnEnd(Activity activity)
    {
        if (activity.Source.Name != "Npgsql")
            return;

        activity.SetTag("db.query.text", null);
        activity.SetTag("server.address", null);
        activity.SetTag("db.npgsql.data_source", null);
        // Npgsql also uses exception.Message as the status for non-PostgreSQL failures.
        if (activity.Status == ActivityStatusCode.Error)
            activity.SetStatus(ActivityStatusCode.Error, "Database operation failed.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _listener.Dispose();
        base.Dispose(disposing);
    }
}
