using System.Reflection;

namespace CapsWriter.Core;

internal static class EmbeddedResources
{
    public static Stream Open(string fileName)
    {
        var name = "CapsWriter.Core.Resources." + fileName;
        return Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
               ?? throw new FileNotFoundException($"Embedded resource {name} is missing.");
    }

    public static string ReadText(string fileName)
    {
        using var reader = new StreamReader(Open(fileName));
        return reader.ReadToEnd();
    }
}
