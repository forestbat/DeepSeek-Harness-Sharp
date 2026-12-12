using System.Text.Json.Serialization;
using Dsh.Software.Storage;

namespace Dsh.Software;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(SoftwareItemStatus))]
[JsonSerializable(typeof(IReadOnlyList<SoftwareItemStatus>))]
[JsonSerializable(typeof(SoftwarePlan))]
[JsonSerializable(typeof(SoftwarePlanUnit))]
[JsonSerializable(typeof(SoftwarePlanStep))]
[JsonSerializable(typeof(SoftwareSkippedItem))]
[JsonSerializable(typeof(SoftwareLowSpace))]
[JsonSerializable(typeof(SoftwareDoctor))]
[JsonSerializable(typeof(SoftwareCatalogSummary))]
[JsonSerializable(typeof(SoftwareExplain))]
[JsonSerializable(typeof(SoftwareRunEvent))]
[JsonSerializable(typeof(SoftwareRunSummary))]
[JsonSerializable(typeof(SoftwareSnapshotItem))]
[JsonSerializable(typeof(SoftwareSnapshot))]
[JsonSerializable(typeof(SoftwareStateData))]
[JsonSerializable(typeof(LatestCacheData))]
[JsonSerializable(typeof(RunRecordData))]
internal partial class SoftwareJsonContext : JsonSerializerContext;
