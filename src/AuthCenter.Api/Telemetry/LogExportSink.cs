using System.Globalization;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Parsing;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace AuthCenter.Api.Telemetry;

/// <summary>
/// Hands the log to OpenTelemetry, which exports it with the resource and the trace of the operation that
/// wrote it. It sends less than the console shows: only what production has to act on and nothing else
/// tells, only the values that the message names, and no credentials or people's data.
/// </summary>
public sealed class LogExportSink(ILoggerProvider openTelemetry) : ILogEventSink
{
    public const LogEventLevel MinimumLevel = LogEventLevel.Warning;

    private const string EntityFramework = "Microsoft.EntityFrameworkCore.";

    // What Azure Monitor accepts in one value.
    private const int MaximumLength = 8192;

    private static readonly MessageTemplateTextFormatter Message = new("{Message:l}", CultureInfo.InvariantCulture);
    private static readonly MessageTemplateParser Templates = new();

    public void Emit(LogEvent logEvent)
    {
        var category = logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var source) && source is ScalarValue { Value: string name }
            ? name
            : "AuthCenter";
        if (IsToldElsewhere(category))
            return;

        // The scopes of ASP.NET Core add the path and the connection to every event: the trace has them.
        var named = logEvent.MessageTemplate.Tokens.OfType<PropertyToken>().Select(token => token.PropertyName).ToHashSet();
        var properties = logEvent.Properties
            .Where(property => named.Contains(property.Key))
            .Select(property => new LogEventProperty(property.Key, Clean(property.Key, property.Value)))
            .ToList();

        // An interpolated message has its values in the template.
        var template = LogRedaction.Clean(logEvent.MessageTemplate.Text);
        var clean = new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            exception: null,
            template == logEvent.MessageTemplate.Text ? logEvent.MessageTemplate : Templates.Parse(template),
            properties);
        using var message = new StringWriter(CultureInfo.InvariantCulture);
        Message.Format(clean, message);

        var attributes = properties
            .Select(property => new KeyValuePair<string, object?>(property.Name, Truncate(Text(property.Value))))
            .ToList();
        // As attributes, and not as the exception itself, because its message cannot be cleaned: the
        // exporter would send it as it is. So everything is in one table, with the message of the log.
        if (logEvent.Exception is { } exception)
        {
            attributes.Add(new("exception.type", exception.GetType().FullName));
            attributes.Add(new("exception.message", Truncate(LogRedaction.Clean(exception.Message))));
            attributes.Add(new("exception.stacktrace", Truncate(LogRedaction.Clean(exception.ToString()))));
        }

        openTelemetry.CreateLogger(category).Log(
            Level(logEvent.Level), default, attributes, exception: null, (_, _) => Truncate(message.ToString()));
    }

    /// <summary>
    /// A request is already a trace, with its result. Entity Framework logs again what its caller logs or
    /// handles, except a save that failed: some callers answer it as a duplicate without logging the cause.
    /// </summary>
    private static bool IsToldElsewhere(string category) =>
        category == "Serilog.AspNetCore.RequestLoggingMiddleware" ||
        category.StartsWith(EntityFramework, StringComparison.Ordinal) && category != EntityFramework + "Update";

    private static LogEventPropertyValue Clean(string name, LogEventPropertyValue value)
    {
        if (LogRedaction.IsSensitive(name))
            return new ScalarValue(LogRedaction.Redacted);
        var text = Text(value);
        var clean = LogRedaction.Clean(text);
        // An unchanged value keeps its type, which the format of the message may need.
        return clean == text ? value : new ScalarValue(clean);
    }

    private static string Text(LogEventPropertyValue value) =>
        value is ScalarValue scalar
            ? Convert.ToString(scalar.Value, CultureInfo.InvariantCulture) ?? string.Empty
            : value.ToString(null, CultureInfo.InvariantCulture);

    private static string Truncate(string text) => text.Length <= MaximumLength ? text : text[..MaximumLength];

    private static LogLevel Level(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal => LogLevel.Critical,
        LogEventLevel.Error => LogLevel.Error,
        LogEventLevel.Warning => LogLevel.Warning,
        LogEventLevel.Information => LogLevel.Information,
        LogEventLevel.Debug => LogLevel.Debug,
        _ => LogLevel.Trace
    };
}
