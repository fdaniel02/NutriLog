using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Npgsql;
using NutriLog.Data;
using NutriLog.Tests.Data;

namespace NutriLog.Tests;

// The whole app with its production configuration, against a real PostgreSQL.
[Collection("Postgres")]
public sealed class StartupTests : IDisposable
{
    readonly WebApplicationFactory<Program> factory;

    readonly PostgresFixture postgres;
    readonly string databaseName = PostgresFixture.NewDatabaseName();

    public StartupTests(PostgresFixture postgres)
    {
        this.postgres = postgres;
        var connectionString = postgres.ConnectionString(databaseName);
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Production")
            .UseSetting("ConnectionStrings:Default", connectionString));
    }

    [Fact]
    public async Task App_starts_and_serves_the_home_page()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Matches("<h1[^>]*>Today</h1>", html);
        Assert.Contains("_framework/blazor.web", html);
    }

    [Fact]
    public async Task Unknown_path_shows_the_not_found_page()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/no-such-page", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("<h1>Not found</h1>", html);
    }

    [Theory]
    [InlineData("/lib/barcode-detector/ponyfill.js", "text/javascript")]
    [InlineData("/lib/barcode-detector/zxing-exported.js", "text/javascript")]
    [InlineData("/lib/barcode-detector/zxing_reader.wasm", "application/wasm")]
    public async Task Serves_the_barcode_decoder_itself(string path, string mediaType)
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public void Logs_are_json_and_skip_ef_core_sql_commands()
    {
        var console = factory.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue;
        var loggers = factory.Services.GetRequiredService<ILoggerFactory>();

        Assert.Equal(ConsoleFormatterNames.Json, console.FormatterName);
        Assert.False(loggers.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").IsEnabled(LogLevel.Information));
        Assert.True(loggers.CreateLogger("Microsoft.EntityFrameworkCore.Migrations").IsEnabled(LogLevel.Information));
    }

    [Fact]
    public async Task Rendering_a_page_logs_no_section_render_mode_warning()
    {
        var logs = new FakeLogCollector();
        using var app = factory.WithWebHostBuilder(b => b
            .ConfigureLogging(l => l.AddProvider(new FakeLoggerProvider(logs))));
        using var client = app.CreateClient();

        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty(logs.GetSnapshot());
        Assert.DoesNotContain(logs.GetSnapshot(), r => r.Category == "Microsoft.AspNetCore.Components.Sections.SectionRegistry");
    }

    [Fact]
    public async Task Pages_retry_database_outages_but_the_migration_does_not()
    {
        var pages = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var migration = factory.Services.GetRequiredKeyedService<IDbContextFactory<AppDbContext>>(DatabaseMigrator.DbFactoryKey);

        await using var pageDb = await pages.CreateDbContextAsync(TestContext.Current.CancellationToken);
        await using var migrationDb = await migration.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.True(pageDb.Database.CreateExecutionStrategy().RetriesOnFailure);
        Assert.False(migrationDb.Database.CreateExecutionStrategy().RetriesOnFailure);
    }

    [Theory]
    [InlineData("/healthz/live")]
    [InlineData("/healthz/ready")]
    public async Task Health_checks_report_healthy(string path)
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Without_the_database_only_readiness_fails()
    {
        using var client = factory.CreateClient();
        await DropDatabaseAsync();

        var live = await client.GetAsync("/healthz/live", TestContext.Current.CancellationToken);
        var ready = await client.GetAsync("/healthz/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("https", true)]
    [InlineData(null, false)]
    public async Task Hsts_is_sent_when_the_proxy_received_https(string? forwardedProto, bool expectHsts)
    {
        using var app = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(IPAddress.Parse("10.42.0.17")))));
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        // UseHsts skips localhost.
        request.Headers.Host = "nutrilog.example";
        if (forwardedProto is not null)
            request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expectHsts, response.Headers.Contains("Strict-Transport-Security"));
    }

    // TestServer has no remote address; ForwardedHeaders only trusts loopback proxies unless told otherwise.
    sealed class RemoteIpStartupFilter(IPAddress proxy) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = proxy;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    [Fact]
    public void A_failed_start_is_logged_as_critical()
    {
        var logs = new FakeLogCollector();
        using var broken = factory.WithWebHostBuilder(b => b
            .UseSetting("ConnectionStrings:Default", postgres.ConnectionString(databaseName, password: "wrong-Password1"))
            .ConfigureLogging(l => l.AddProvider(new FakeLoggerProvider(logs))));

        Assert.ThrowsAny<Exception>(() => broken.CreateClient());

        var failure = Assert.Single(logs.GetSnapshot(), r => r.Level == LogLevel.Critical);
        Assert.Equal(3, failure.Id.Id);
        Assert.Equal(PostgresErrorCodes.InvalidPassword, Assert.IsType<PostgresException>(failure.Exception).SqlState);
    }

    // The app can't start without its database (it migrates at startup), so the database goes away afterwards.
    async Task DropDatabaseAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await postgres.ExecuteAsync($"DROP DATABASE {databaseName} WITH (FORCE)");
    }

    public void Dispose() => factory.Dispose();
}
