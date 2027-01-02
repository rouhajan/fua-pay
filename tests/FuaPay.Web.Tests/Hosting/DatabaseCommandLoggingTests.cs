using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FuaPay.Web.Tests.Hosting;

public sealed class DatabaseCommandLoggingTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void OperationalProfile_SuppressesRoutineDatabaseCommandLogs(
        string environment)
    {
        using var factory = CreateLoggerFactory(environment);

        var database = factory.CreateLogger(
            "Microsoft.EntityFrameworkCore.Database.Command");

        Assert.False(
            database.IsEnabled(LogLevel.Information),
            "Routine EF Database.Command Information must be disabled.");

        AssertPreservedLogs(factory);
    }

    [Fact]
    public void DevelopmentProfile_PreservesDatabaseCommandInformation()
    {
        using var factory = CreateLoggerFactory("Development");

        Assert.True(factory.CreateLogger(
            "Microsoft.EntityFrameworkCore.Database.Command")
            .IsEnabled(LogLevel.Information));

        AssertPreservedLogs(factory);
    }

    private static void AssertPreservedLogs(ILoggerFactory factory)
    {
        var database = factory.CreateLogger(
            "Microsoft.EntityFrameworkCore.Database.Command");

        Assert.True(database.IsEnabled(LogLevel.Warning));
        Assert.True(database.IsEnabled(LogLevel.Error));
        Assert.True(database.IsEnabled(LogLevel.Critical));

        Assert.True(factory.CreateLogger("FuaPay.Web")
            .IsEnabled(LogLevel.Information));

        Assert.True(factory.CreateLogger(
            "Microsoft.EntityFrameworkCore.Infrastructure")
            .IsEnabled(LogLevel.Information));

        var aspNet = factory.CreateLogger(
            "Microsoft.AspNetCore.Hosting.Diagnostics");

        Assert.False(aspNet.IsEnabled(LogLevel.Information));
        Assert.True(aspNet.IsEnabled(LogLevel.Warning));
    }

    private static ILoggerFactory CreateLoggerFactory(string environment)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(FindWebProjectDirectory())
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile($"appsettings.{environment}.json", optional: false)
            .Build();

        return LoggerFactory.Create(logging => logging
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddConsole());
    }

    private static string FindWebProjectDirectory()
    {
        DirectoryInfo? directory =
            new(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "src",
                "FuaPay.Web");

            if (File.Exists(Path.Combine(candidate, "appsettings.json")))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Adresar src/FuaPay.Web nebyl nalezen.");
    }
}
