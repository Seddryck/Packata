using System.ComponentModel;
using System.Net;
using Packata.Application.Products;
using Packata.Storages;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal abstract class ProductOutputSettings : CommandSettings
{
    [CommandArgument(0, "<SOURCE>")]
    [Description("Local ODPS YAML or JSON file.")]
    public required string Source { get; init; }

    [CommandOption("--port|--port-id <ID>")]
    [Description("Stable output port ID (required, alias --port-id).")]
    public string PortId { get; init; } = "";

    [CommandOption("--contract <ID=PATH>")]
    [Description("Bind an ID or ID@version to an ODCS path relative to the product. Repeat for dependencies.")]
    public string[] Contracts { get; init; } = [];

    [CommandOption("--asset <ID>")]
    [Description("Exact output asset ID. Defaults to the only contract asset.")]
    public string[] Assets { get; init; } = [];

    [CommandOption("--publish-server <NAME>")]
    [Description("Select the declared API server for one asset. Defaults to the only API server.")]
    public string? PublishServer { get; init; }

    [CommandOption("--route <ASSET=SERVER>")]
    [Description("Select an output asset and its API server together. Repeat to publish multiple assets.")]
    public string[] Routes { get; init; } = [];

    [CommandOption("--binding <INDEX>")]
    [Description("Zero-based local source binding. Defaults to the only binding.")]
    public int? Binding { get; init; }

    [CommandOption("--connector <SCHEME=ID>")]
    [Description("Override a connector preference for local reads. Repeatable.")]
    public string[] Connectors { get; init; } = [];

    [CommandOption("--connection-env <ENDPOINT=VARIABLE>")]
    [Description("Read a local database URL from an environment variable.")]
    public string[] ConnectionEnvironment { get; init; } = [];

    [CommandOption("--access-token-file-env <ENDPOINT=VARIABLE>")]
    [Description("Read a SQL Server token file path from an environment variable.")]
    public string[] AccessTokenFileEnvironment { get; init; } = [];

    [CommandOption("--staging-maximum-bytes <COUNT>")]
    [Description("Maximum bytes staged for non-seekable Excel/Parquet data.")]
    [DefaultValue(SeekableStaging.DefaultMaximumBytes)]
    public long StagingMaximumBytes { get; init; } = SeekableStaging.DefaultMaximumBytes;

    internal IReadOnlyList<ProductAssetSelection> Selections()
    {
        if (Routes.Length == 0)
            return Assets.DefaultIfEmpty().Select(id => new ProductAssetSelection(id, PublishServer, Binding)).ToArray();
        return Routes.Select(route => route.Split('=', 2))
            .Select(pair => new ProductAssetSelection(pair[0], pair[1], Binding)).ToArray();
    }

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(PortId)) return ValidationResult.Error("Select an output port by stable ID with --port.");
        if (Binding < 0 || StagingMaximumBytes <= 0) return ValidationResult.Error("Use a nonnegative binding and a positive staging limit.");
        if (Assets.Any(string.IsNullOrWhiteSpace) || Assets.Distinct().Count() != Assets.Length)
            return ValidationResult.Error("--asset must select unique non-empty asset IDs.");
        if (Routes.Length > 0) return ValidateRoutes();
        if (PublishServer is not null && (string.IsNullOrWhiteSpace(PublishServer) || Assets.Length > 1))
            return ValidationResult.Error("--publish-server selects one asset. Use --route for multiple assets.");
        return ValidationResult.Success();
    }

    private ValidationResult ValidateRoutes()
    {
        if (Assets.Length > 0 || PublishServer is not null
            || Routes.Select(route => route.Split('=', 2)).Any(parts => parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace)))
            return ValidationResult.Error("Use --route ASSET=SERVER without --asset or --publish-server.");
        return ValidationResult.Success();
    }
}

internal sealed class ProductServeSettings : ProductOutputSettings
{
    [CommandOption("--address <IP>")]
    [Description("Override the listener IP address. Defaults to loopback.")]
    public string? Address { get; init; }

    [CommandOption("--listen-port <PORT>")]
    [Description("Override the HTTP listener port. Use 0 for an available port.")]
    public int? ListenPort { get; init; }

    [CommandOption("--batch-size <COUNT>")]
    [Description("Maximum rows per flush, block or batch.")]
    public int BatchSize { get; init; } = 128;

    [CommandOption("--maximum-buffer-bytes <COUNT>")]
    [Description("Maximum logical row, block or batch buffer bytes.")]
    public int MaximumBufferBytes { get; init; } = 1024 * 1024;

    public override ValidationResult Validate()
    {
        if (Address is not null && !IPAddress.TryParse(Address, out _)) return ValidationResult.Error("--address must be an IP address.");
        if (ListenPort is < 0 or > 65535) return ValidationResult.Error("--listen-port must be between 0 and 65535.");
        if (BatchSize <= 0 || MaximumBufferBytes <= 0) return ValidationResult.Error("Buffer limits must be positive.");
        return base.Validate();
    }
}

internal sealed class ProductPreviewSettings : ProductOutputSettings
{
    [CommandOption("--remote")]
    [Description("Read the published NDJSON or Arrow API. By default preview computes from local sources.")]
    public bool Remote { get; init; }

    [CommandOption("--api-token-env <VARIABLE>")]
    [Description("Read the remote bearer token from this environment variable.")]
    public string? ApiTokenEnvironment { get; init; }

    [CommandOption("--limit <COUNT>")]
    [Description("Maximum data rows to return.")]
    [DefaultValue(20)]
    [TypeConverter(typeof(PreviewLimitConverter))]
    public int Limit { get; init; } = 20;

    [CommandOption("--columns <NAMES>")]
    [Description("Comma-separated output field names in the desired order.")]
    public string? Columns { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("Output representation (table, json or csv).")]
    [DefaultValue("table")]
    public string OutputFormat { get; init; } = "table";

    [CommandOption("-o|--output <PATH>")]
    [Description("Write the sample to a new file.")]
    public string? Output { get; init; }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (Assets.Length > 1 || Routes.Length > 1) return ValidationResult.Error("Preview selects one output asset.");
        var source = ValidateSource();
        return source.Successful ? ValidateOutput() : source;
    }

    private ValidationResult ValidateSource()
    {
        if (!Remote && ApiTokenEnvironment is not null) return ValidationResult.Error("--api-token-env requires --remote.");
        if (Remote && (Binding is not null || Connectors.Length + ConnectionEnvironment.Length + AccessTokenFileEnvironment.Length > 0))
            return ValidationResult.Error("Remote preview cannot use local source options.");
        return ValidationResult.Success();
    }

    private ValidationResult ValidateOutput()
    {
        if (Limit <= 0) return ValidationResult.Error("--limit must be a positive integer.");
        if (OutputFormat is not ("table" or "json" or "csv")) return ValidationResult.Error("--output-format must be table, json, or csv.");
        var columns = Columns?.Split(',', StringSplitOptions.TrimEntries);
        if (columns is not null && (columns.Any(string.IsNullOrWhiteSpace) || columns.Distinct().Count() != columns.Length))
            return ValidationResult.Error("--columns requires unique non-empty column names.");
        return OptionValidation.Output(Output);
    }
}
