using System.Text.Json;
using System.Text.Json.Serialization;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using Spectre.Console.Cli;
namespace Packata.Cli;
internal sealed class GenerateCommand : AsyncCommand<GenerateSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, GenerateSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken);
            var options = settings.GenerationOptions;
            if (settings.PartitionPolicy is { } path)
            {
                using var stream = File.OpenRead(path);
                var policy = await JsonSerializer.DeserializeAsync<RelationalPartitionPolicy>(stream, PartitionJson, cancellationToken)
                    ?? throw new JsonException("A partition policy object is required.");
                options = options with { DdlOptions = options.DdlOptions! with { PartitionPolicy = policy } };
            }

            return await ExportCommand.GenerateAsync(source, options, settings.Template, settings.Output, cancellationToken);
        }
        catch (JsonException error) when (settings.PartitionPolicy is not null)
        {
            CommandOutput.Diagnostic(new("PROV009", MappingSeverity.Error,
                "$.partitionPolicy" + (error.Path?.TrimStart('$') ?? ""), "Invalid partition policy JSON."));
            return ExitCodes.InvalidDocument;
        }
        catch (Exception error) { CommandOutput.Diagnostic(CommandOutput.Failure(error)); return CommandOutput.FailureExitCode(error); }
    }

    private static readonly JsonSerializerOptions PartitionJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}
