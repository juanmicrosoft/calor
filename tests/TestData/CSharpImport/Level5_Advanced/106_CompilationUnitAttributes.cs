using System;
using System.Reflection;

[assembly: AssemblyMetadata("feature", "unit attributes")]
[module: CLSCompliant(false)]

public static class MetadataProbe
{
    public static int Value() => 106;
}
