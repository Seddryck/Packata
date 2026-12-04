using Packata.Application.Validation;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SchemaRevisionsCommand : Command<PresentationSettings>
{
    public override int Execute(CommandContext context, PresentationSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return CliOutput.Run(() =>
        {
            using var output = new OutputDestination(settings.Output);
            var revisions = DescriptorProfiles.OdcsSchemaRevisions;
            if (settings.OutputFormat == "json") CommandOutput.Json(new { schemaVersion = 1, revisions }, output.Writer);
            else foreach (var revision in revisions) output.Writer.WriteLine($"{revision.Id} (SHA-256 {revision.Sha256})");
            output.Commit();
        });
    }
}
