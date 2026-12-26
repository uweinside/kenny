using System.Xml.Linq;

namespace Kenny.Core.Escl;

/// <summary>XML namespaces of eSCL (the "scan" schema) and PWG semantic model.</summary>
public static class EsclNames
{
    public static readonly XNamespace Scan = "http://schemas.hp.com/imaging/escl/2011/05/03";
    public static readonly XNamespace Pwg = "http://www.pwg.org/schemas/2010/12/sm";
}
