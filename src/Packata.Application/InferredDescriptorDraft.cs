using Packata.Application.Validation;
using Packata.Core.Contracts;

namespace Packata.Application;

/// <summary>Renders and validates a metadata-only descriptor draft before publication.</summary>
public static class InferredDescriptorDraft
{
    public static MappingResult<string> Create(DataAsset asset, string format, bool strict = true,
        ContractMappingOptions? mappingOptions = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (content, warnings) = InferredDescriptorWriter.Create(asset, format);
        var diagnostics = warnings.Select(w => new MappingDiagnostic("INFERENCE_TARGET_LOSS",
            strict ? MappingSeverity.Error : MappingSeverity.Warning, asset.Id, w)).ToList();
        if (strict && warnings.Count > 0) return new(null, diagnostics);
        var validation = DescriptorValidation.Validate(content, format, DescriptorValidation.DefaultLayers, null,
            cancellationToken, mappingOptions ?? ContractMappingOptions.Default);
        diagnostics.AddRange(validation.Diagnostics.Select(d => new MappingDiagnostic(d.Code, d.Severity, d.SourcePath, d.Message)));
        return new(validation.Valid ? content : null, diagnostics);
    }
}
