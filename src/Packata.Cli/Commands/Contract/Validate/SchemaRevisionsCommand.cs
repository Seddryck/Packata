using Packata.Application.Validation;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SchemaRevisionsCommand : Command<SchemaRevisionsCommand.Settings>
{
    internal sealed class Settings : CommandSettings;

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        foreach (var revision in DescriptorProfiles.OdcsSchemaRevisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.Out.WriteLine(revision == DescriptorProfiles.DefaultOdcsSchemaRevision ? $"{revision} (default)" : revision);
        }
        return ExitCodes.Success;
    }
}
