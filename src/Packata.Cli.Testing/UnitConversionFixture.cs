namespace Packata.Cli.Testing;

internal static class UnitConversionFixture
{
    internal static string Write(CliWorkspace workspace, string reference = "../source/contract.yaml#/schema/measurements/properties/activePower",
        string targetUnit = "MW", string operation = "ucum::unit-conversion", string sourceUnit = "kW", bool writeCsv = true)
    {
        if (writeCsv) workspace.Write("source/data/readings.csv", "label,actual_power\r\nfirst,1500\r\nsecond,2500\r\n");
        workspace.Write("source/contract.yaml", $$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: input-power
            version: '1.0.0'
            status: draft
            servers:
              - {server: readings_csv, type: local, path: data/readings.csv, format: csv}
            schema:
              - name: input
                id: measurements
                properties:
                  - {name: label, logicalType: string}
                  - name: inputPower
                    id: activePower
                    physicalName: actual_power
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: {{sourceUnit}}}]
            """);
        return workspace.Write("output/converted.odcs.yaml", $$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: converted-power
            version: '1.0.0'
            status: draft
            schema:
              - name: converted
                properties:
                  - name: power
                    logicalType: number
                    logicalTypeOptions: {precision: 12, scale: 3}
                    customProperties: [{vendor: packata, property: unit, value: {{targetUnit}}}]
                    transformSourceObjects: ['{{reference}}']
                    transformLogic: '{{operation}}'
                  - name: label
                    logicalType: string
            """);
    }
}
