using System.Diagnostics;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace NutriLog;

public static class Telemetry
{
    public const string Name = "NutriLog";

    public static readonly ActivitySource ActivitySource = new(Name);

    static readonly string[] BlazorSources = ["Microsoft.AspNetCore.Components", "Microsoft.AspNetCore.Components.Server.Circuits"];
    const string BlazorLifecycleMeter = "Microsoft.AspNetCore.Components.Lifecycle";

    // Only with a collector to send to: without one, the OTLP exporter keeps failing against localhost:4317.
    public static IServiceCollection AddAppTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            return services;

        var serviceName = configuration["OTEL_SERVICE_NAME"] ?? Name;
        // The generated instance id is a new UUID at every start, and becomes the metrics' instance label: each restart
        // would start a new set of series. There is only ever one pod (the Deployment is Recreate).
        services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService(serviceName, autoGenerateServiceInstanceId: false, serviceInstanceId: serviceName))
            .WithTracing(tracing => tracing
                .AddSource(Name)
                .AddSource(BlazorSources)
                .AddAspNetCoreInstrumentation(options =>
                {
                    options.EnableAspNetCoreSignalRSupport = false;
                    options.Filter = context => IsTraced(context.Request.Path);
                })
                .AddHttpClientInstrumentation()
                .AddNpgsql()
                .AddProcessor<SpanNames>())
            .WithMetrics(metrics => metrics
                .AddMeter(Name)
                .AddAspNetCoreInstrumentation()
                // AddAspNetCoreInstrumentation adds all of ASP.NET Core's meters, Blazor's included, so only a view can
                // leave one out. The lifecycle meter's histograms per component are over a thousand series that nothing
                // reads, and Grafana Cloud's free tier allows 10k in all.
                .AddView(instrument => instrument.Meter.Name == BlazorLifecycleMeter ? MetricStreamConfiguration.Drop : null)
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddNpgsqlInstrumentation())
            .WithLogging()
            .UseOtlpExporter();
        return services;
    }

    // Static files, Blazor's connection requests (/_blazor/negotiate, the WebSocket) and health probes are plumbing.
    // Nothing that is traced runs as their child: the Blazor event and SQL spans start their own traces. (The health
    // check's own SQL span is dropped with its request, which is what we want.)
    public static bool IsTraced(PathString path) =>
        !Path.HasExtension(path.Value) && !path.StartsWithSegments("/_blazor") && !path.StartsWithSegments("/healthz");
}
