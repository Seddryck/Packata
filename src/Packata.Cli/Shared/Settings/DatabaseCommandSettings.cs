using System.ComponentModel;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal abstract class DatabaseCommandSettings : DescriptorFormatSettings
{
    [CommandOption("--connector <SCHEME=ID>")]
    [Description("Override a connector preference for this invocation; repeatable.")]
    public string[] Connectors { get; init; } = [];

    [CommandOption("--connection-env <BINDING>")]
    [Description("Read a runtime URL using ENDPOINT=VARIABLE for a descriptor, or VARIABLE for direct database inference.")]
    public string[] ConnectionEnvironment { get; init; } = [];

    [CommandOption("--access-token-file-env <ENDPOINT=VARIABLE>")]
    [Description("Use SQL Server token authentication with a credential file named by an environment variable. Repeatable.")]
    public string[] AccessTokenFileEnvironment { get; init; } = [];
}
