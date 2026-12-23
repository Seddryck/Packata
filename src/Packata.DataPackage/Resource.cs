using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Packata.DataPackage;

public partial class Resource
{
    [Newtonsoft.Json.JsonProperty("packata:semanticReferences")]
    [YamlDotNet.Serialization.YamlMember(Alias = "packata:semanticReferences", ApplyNamingConventions = false)]
    public string? SemanticReferences { get; set; }
    public Resource()
        => RootPath = string.Empty;

    public Resource(string rootPath)
        => RootPath = rootPath;

    /// <summary>
    /// The root path of the data package.
    /// </summary>
    /// <value>
    /// The root path of the data package.
    /// </value>
    public string RootPath { get; }
}
