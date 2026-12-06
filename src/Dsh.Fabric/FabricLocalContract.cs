using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dsh.Fabric;

/** Shared native command fields, projected from Fabric's local API v1 schema. */
public static class FabricLocalContract
{
    public static JsonElement Contract { get; } = Load();

    public static string SchemaSha256 { get; } = ComputeSchemaSha256(Contract);

    public static string ComputeSchemaSha256(JsonElement root)
    {
        using var buffer = new MemoryStream();
        var options = new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false,
        };
        using (var writer = new Utf8JsonWriter(buffer, options))
            WriteCanonical(writer, root, skipIntegrityField: true);

        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    public static bool VerifyCatalogHash()
        => Contract.TryGetProperty("source_schema_sha256", out var declared)
           && string.Equals(declared.GetString(), SchemaSha256, StringComparison.OrdinalIgnoreCase);

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, bool skipIntegrityField)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .Where(property => !skipIntegrityField || !string.Equals(property.Name, "source_schema_sha256", StringComparison.Ordinal))
                             .OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value, skipIntegrityField: false);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item, skipIntegrityField: false);
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static JsonElement Load()
    {
        using var stream = typeof(FabricLocalContract).Assembly.GetManifestResourceStream("Dsh.Fabric.LocalApiCatalog.json")
            ?? throw new InvalidOperationException("The native Fabric command contract is missing.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }
}
