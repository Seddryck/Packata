using System.ComponentModel;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal abstract class DatabaseCommandSettings : ContractSourceSettings
{
    [CommandOption("--connector <SCHEME=ID>")]
    [Description("Override a connector preference for this invocation; repeatable.")]
    public string[] Connectors { get; init; } = [];

    [CommandOption("--connection-env <ENDPOINT=VARIABLE>")]
    [Description("Read a runtime endpoint connection URL from an environment variable; repeatable.")]
    public string[] ConnectionEnvironment { get; init; } = [];

    [CommandOption("--access-token-file-env <ENDPOINT=VARIABLE>")]
    [Description("Use SQL Server token authentication with a credential file named by an environment variable. Repeatable.")]
    public string[] AccessTokenFileEnvironment { get; init; } = [];
}
