using System.Text.Json;

namespace Dsh.Fabric;

/** Shared native command fields, projected from Fabric's pinned local API v1 schema. */
public static class FabricLocalContract
{
    public static JsonElement Contract { get; } = Load();

    private static JsonElement Load()
    {
        using var stream = typeof(FabricLocalContract).Assembly.GetManifestResourceStream("Dsh.Fabric.LocalApiCatalog.json")
            ?? throw new InvalidOperationException("The native Fabric command contract is missing.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }
}
