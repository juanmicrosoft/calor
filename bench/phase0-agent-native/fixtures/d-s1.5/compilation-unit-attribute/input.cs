using System;
using System.Reflection;

[assembly: CLSCompliant(true)]
[module: CLSCompliant(false)]

public static class MetadataFixture
{
    public static int Run()
    {
        return Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(CLSCompliantAttribute), false).Length * 10
            + Assembly.GetExecutingAssembly().ManifestModule.GetCustomAttributes(typeof(CLSCompliantAttribute), false).Length;
    }
}
