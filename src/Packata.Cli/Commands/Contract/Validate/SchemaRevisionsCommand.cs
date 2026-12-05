using Packata.Application.Validation;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SchemaRevisionsSettings : CommandSettings
{
}

internal sealed class SchemaRevisionsCommand : Command<SchemaRevisionsSettings>
{
    public override int Execute(CommandContext context, SchemaRevisionsSettings settings, CancellationToken cancellationToken)
    {
        foreach (var revision in DescriptorProfiles.OdcsSchemaRevisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.Out.WriteLine(revision == DescriptorProfiles.DefaultOdcsSchemaRevision ? $"{revision} (default)" : revision);
        }
        return ExitCodes.Success;
    }
}
