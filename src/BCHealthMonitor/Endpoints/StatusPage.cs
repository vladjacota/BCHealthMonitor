using System.Globalization;
using System.Net;
using System.Text;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services.Probing;

namespace BCHealthMonitor.Endpoints;

/// <summary>Everything the status page shows. All of it is in memory; building the page does no I/O.</summary>
public sealed record StatusPageInput(
    HealthSnapshot Snapshot,
    DateTimeOffset Now,
    BCInstanceOptions Options,
    bool StartupComplete,
    string? DrainReason,
    SchedulerState Scheduler,
    string ServerName,
    string MonitorVersion,
    string? BcVersion);

/// <summary>
/// Operator-first status page (docs/STATUS_PAGE.md): does this node take traffic and if not why, per load-balancer
/// pool; how close it is to being taken out; whether BC serves requests; the scheduler. Pure: no I/O, no JavaScript,
/// no external requests, every dynamic value HTML-encoded, status always as text plus color.
/// </summary>
public static class StatusPage
{
    private const string Css =
        "body{font:14px/1.4 'Segoe UI',sans-serif;background:#0f172a;color:#e2e8f0;margin:0;padding:1.5rem}" +
        "main{max-width:760px;margin:auto}h1{font-size:1.1rem;margin:0 0 .75rem}" +
        "h2{font-size:.75rem;color:#94a3b8;text-transform:uppercase;letter-spacing:.05em;margin:1.25rem 0 .4rem}" +
        ".banner{padding:.75rem 1rem;border-radius:6px;border:1px solid;font-size:1rem}" +
        ".banner b{margin-right:.75rem}.banner small{float:right;color:#94a3b8}" +
        "table{width:100%;border-collapse:collapse}th,td{text-align:left;padding:.3rem .5rem;border-bottom:1px solid #1e293b;vertical-align:top}" +
        "th{width:11rem;color:#94a3b8;font-weight:normal}td.s{width:5.5rem;font-weight:600}" +
        ".ok{color:#22c55e;border-color:#22c55e}.warn{color:#eab308;border-color:#eab308}.bad{color:#ef4444;border-color:#ef4444}" +
        ".dim{color:#94a3b8}ul{margin:0;padding-left:1.25rem}footer{margin-top:1.5rem;color:#64748b;font-size:.75rem}";

    public static string Render(StatusPageInput input)
    {
        var (s, now, o) = (input.Snapshot, input.Now, input.Options);
        EndpointAnswer Answer(LbEndpoint e) => EndpointAnswer.For(e, s, now, o, input.StartupComplete, input.DrainReason);
        var ready = Answer(LbEndpoint.Ready);

        var html = new StringBuilder(4096);
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta http-equiv=\"refresh\" content=\"10\">")
            .Append("<title>").Append(H(o.Name)).Append(" - BC Health Monitor</title><style>").Append(Css).Append("</style></head><body><main>")
            .Append("<h1>").Append(H(o.Name)).Append(" on ").Append(H(input.ServerName)).Append("</h1>");

        // Banner: does this node take traffic, and why not?
        var (state, cls) = ready.State switch
        {
            "Starting" => ("STARTING", "warn"),
            "Draining" => ("DRAINING", "bad"),
            _ => ready.InRotation ? ("READY", "ok") : ("NOT READY", "bad")
        };
        var bannerReason = ready.Result?.Checks.GetValueOrDefault("bc_health")?.Message ?? ready.Reason;
        html.Append("<div class=\"banner ").Append(cls).Append("\"><b>").Append(state).Append("</b>").Append(H(bannerReason))
            .Append("<small>").Append(s.Fast is { } f ? $"data {Seconds(now - f.At)} old" : "no data yet").Append("</small></div>");

        // Load balancer pools
        html.Append("<h2>Load balancer</h2><table>");
        Pool(html, "Web client pool", Answer(LbEndpoint.Client));
        Pool(html, "Web services pool", Answer(LbEndpoint.WebServices));
        html.Append("</table>");

        // Capacity: how close to being taken out
        html.Append("<h2>Capacity</h2><table>");
        Capacity(html, "Client sessions", HealthEvaluator.ClientSessions(s.Capacity, o.Thresholds, now, o.Probes));
        Capacity(html, "Web service sessions", HealthEvaluator.WebServiceSessions(s.Capacity, o.Thresholds, now, o.Probes));
        html.Append("</table>");

        // BC: is it serving requests?
        html.Append("<h2>Business Central</h2><table>");
        Row(html, "Version", "", input.BcVersion ?? "unknown", "");
        if (s.Deep is { } deep)
        {
            var (text, deepCls) = deep.Outcome switch
            {
                DeepOutcome.Pass => ("Pass", "ok"),
                DeepOutcome.PassUnverified => ("Answers", "warn"),
                _ => ("Fail", "bad")
            };
            var note = deep.Outcome switch
            {
                DeepOutcome.PassUnverified => "serving requests not verified: the monitor's account is not a BC user. ",
                DeepOutcome.Fail => $"{deep.ConsecutiveFailures} in a row: {deep.Detail}. ",
                _ => ""
            };
            Row(html, "Deep check", deepCls, text, $"{note}{Seconds(now - deep.At)} ago, {deep.LatencyMs} ms");
        }
        else
        {
            Row(html, "Deep check", "warn", "Not run", "waiting for the first authenticated request");
        }
        html.Append("</table>");

        // Scheduler
        var sch = input.Scheduler;
        html.Append("<h2>Task scheduler</h2><table>");
        var (running, runningNote) = sch.Effective is { } effective ? (OnOff(effective), "")
            : sch.Configured is { } configured ? (OnOff(configured), "configured value; the running value is not verified")
            : ("unknown", sch.SettingDetail ?? "");
        Row(html, "Running", "", running, runningNote);
        if (sch.ControlEnabled)
        {
            Row(html, "Should be", "", OnOff(sch.Desired), sch.OverrideActive ? "manual override" : "");
            Row(html, "Restart pending", sch.RestartPending ? "warn" : "", sch.RestartPending ? "yes" : "no", "");
        }
        if (sch.Halted is { } halted)
        {
            Row(html, "Halted", "bad", "yes", halted);
        }
        if (sch.Operation is { } operation)
        {
            Row(html, "In progress", "warn", "yes", operation);
        }
        Row(html, "Reason", "", "", sch.Reason);
        html.Append("</table>");

        // Warnings: only what is not passing (CPU and memory only warn since 1.2.0)
        var warnings = new List<string>();
        AddWarning(warnings, "CPU", HealthEvaluator.Cpu(s.Capacity, o.Thresholds), "%");
        AddWarning(warnings, "Memory", HealthEvaluator.Memory(s.Capacity, o.Thresholds), "%");
        AddWarning(warnings, "Total sessions", HealthEvaluator.TotalSessions(s.Capacity, o.Thresholds, now, o.Probes), "");
        if (warnings.Count > 0)
        {
            html.Append("<h2>Warnings</h2><ul class=\"warn\">");
            foreach (var w in warnings)
            {
                html.Append("<li>").Append(w).Append("</li>");
            }
            html.Append("</ul>");
        }

        html.Append("<footer>").Append(H(input.ServerName)).Append(" &middot; ").Append(H(o.Name))
            .Append(" &middot; monitor ").Append(H(input.MonitorVersion)).Append(" &middot; refreshes every 10 s</footer></main></body></html>");
        return html.ToString();
    }

    private static void Pool(StringBuilder html, string name, EndpointAnswer answer) =>
        Row(html, name, answer.InRotation ? "ok" : "bad", answer.InRotation ? "IN" : "OUT",
            answer.InRotation ? "" : $"{answer.State}: {answer.Reason}");

    private static void Capacity(StringBuilder html, string name, CheckResult check)
    {
        var cls = Class(check.Status);
        if (check.Value is not { } value)
        {
            Row(html, name, cls, "-", check.Message ?? "");
            return;
        }

        var limits = check.Warning is { } w ? $"warning at {w:0}" : "";
        var detail = string.Join(". ", new[] { limits, check.Message ?? "" }.Where(x => x.Length > 0));
        Row(html, name, cls, $"{value:0} / {check.Max:0}", detail);
    }

    private static void AddWarning(List<string> warnings, string name, CheckResult check, string unit)
    {
        if (check.Status == HealthStatus.Healthy)
        {
            return;
        }

        var value = check.Value is { } v ? $" {v.ToString("0.#", CultureInfo.InvariantCulture)}{unit}" : "";
        var limits = check.Warning is { } w ? $" (warning {w:0}{unit}, max {check.Max:0}{unit})" : "";
        warnings.Add(H($"{name}{value}{limits}{(check.Message is { } m ? $": {m}" : "")}"));
    }

    /// <summary>One table row; every argument is encoded here.</summary>
    private static void Row(StringBuilder html, string name, string cls, string status, string detail)
    {
        html.Append("<tr><th>").Append(H(name)).Append("</th><td class=\"s ").Append(cls).Append("\">").Append(H(status))
            .Append("</td><td>").Append(H(detail)).Append("</td></tr>");
    }

    private static string Class(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "ok",
        HealthStatus.Degraded => "warn",
        _ => "bad"
    };

    private static string OnOff(bool value) => value ? "on" : "off";

    private static string Seconds(TimeSpan age) =>
        age.TotalSeconds < 10 ? $"{age.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s" : $"{age.TotalSeconds:0} s";

    private static string H(string? value) => WebUtility.HtmlEncode(value ?? "");
}
