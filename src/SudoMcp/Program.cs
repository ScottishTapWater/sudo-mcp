using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SudoMcp.Configuration;
using SudoMcp.Models;
using SudoMcp.Services;

Option<string?> blocklistFileOption = new("--blocklist-file", "-b")
{
    Description = "Path to custom blocklist JSON file (uses embedded default if not specified)"
};

Option<bool> noBlocklistOption = new("--no-blocklist")
{
    Description = "Disable blocklist validation (DANGEROUS)"
};

Option<string> auditLogOption = new("--audit-log", "-a")
{
    Description = "Path to audit log file",
    DefaultValueFactory = _ =>
    {
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Logs/sudo-mcp/audit.log");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "sudo-mcp", "audit.log");
        return "/var/log/sudo-mcp/audit.log";
    }
};

Option<int> timeoutOption = new("--timeout", "-t")
{
    Description = "Default command execution timeout in seconds",
    DefaultValueFactory = _ => 15
};

RootCommand rootCommand = new("sudo-mcp: MCP server for privileged command execution");
rootCommand.Options.Add(blocklistFileOption);
rootCommand.Options.Add(noBlocklistOption);
rootCommand.Options.Add(auditLogOption);
rootCommand.Options.Add(timeoutOption);

rootCommand.SetAction(async (result, cancellationToken) =>
{
    string? blocklistFile = result.GetValue(blocklistFileOption);
    bool noBlocklist = result.GetValue(noBlocklistOption);
    string auditLog = result.GetRequiredValue(auditLogOption);
    int timeout = result.GetValue(timeoutOption);

    // Clients can start the server in a large directory tree. Avoid recursive configuration watches.
    Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
    HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

    // CRITICAL: All logs to stderr for stdio transport compatibility
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });

    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly();

    builder.Services.AddSingleton(new ExecutionOptions
    {
        AuditLogPath = auditLog,
        TimeoutSeconds = timeout
    });

    builder.Services.AddSingleton<CommandValidator>(sp =>
    {
        ILogger<CommandValidator> logger = sp.GetRequiredService<ILogger<CommandValidator>>();

        if (noBlocklist)
        {
            logger.LogWarning("⚠️ BLOCKLIST DISABLED - All commands will be allowed!");
            return new CommandValidator();
        }

        BlocklistConfiguration blocklist;

        if (!string.IsNullOrWhiteSpace(blocklistFile))
        {
            // Custom blocklist file specified
            if (!File.Exists(blocklistFile))
            {
                throw new FileNotFoundException(
                    $"Blocklist file not found: {blocklistFile}");
            }

            logger.LogInformation("Loading custom blocklist from: {BlocklistFile}", blocklistFile);
            string json = File.ReadAllText(blocklistFile);

            JsonSerializerOptions jsonOptions = new() { PropertyNameCaseInsensitive = true };
            BlocklistFileRoot? root = JsonSerializer.Deserialize<BlocklistFileRoot>(json, jsonOptions);

            if (root?.BlockedCommands is null)
            {
                throw new InvalidOperationException(
                    $"Invalid blocklist file format: {blocklistFile}. Expected 'BlockedCommands' root element.");
            }

            blocklist = root.BlockedCommands.ToConfiguration();
        }
        else
        {
            // Use embedded default
            logger.LogInformation("Using embedded default blocklist");
            blocklist = DefaultBlocklist.Configuration;
        }

        return new CommandValidator(blocklist);
    });

    if (OperatingSystem.IsWindows())
        builder.Services.AddScoped<IPrivilegedExecutor, WindowsSudoExecutor>();
    else if (OperatingSystem.IsMacOS())
        builder.Services.AddScoped<IPrivilegedExecutor, SudoExecutor>();
    else
        builder.Services.AddScoped<IPrivilegedExecutor, PkexecExecutor>();

    builder.Services.AddScoped<AuditLogger>();

    IHost host = builder.Build();

    ILogger<Program> logger = host.Services.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("sudo-mcp starting...");

    if (noBlocklist)
    {
        logger.LogInformation("Blocklist: DISABLED");
    }
    else if (!string.IsNullOrWhiteSpace(blocklistFile))
    {
        logger.LogInformation("Blocklist: {Blocklist}", blocklistFile);
    }
    else
    {
        logger.LogInformation("Blocklist: embedded default");
    }

    logger.LogInformation("Audit log: {AuditLog}", auditLog);
    logger.LogInformation("Timeout: {Timeout} seconds", timeout);

    await host.RunAsync(cancellationToken);
});

return await rootCommand.Parse(args).InvokeAsync();

/// <summary>
/// Root element for blocklist JSON files (wraps BlockedCommands).
/// </summary>
file class BlocklistFileRoot
{
    public BlocklistDto? BlockedCommands { get; init; }
}