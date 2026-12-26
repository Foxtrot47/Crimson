using System.Text.Json.Serialization;

namespace Crimson.Providers.Ea;

[JsonSerializable(typeof(EaSession))]
[JsonSerializable(typeof(EaCatalogSnapshot))]
[JsonSerializable(typeof(EaInstalledGame[]))]
[JsonSerializable(typeof(EaInstallManager.PendingOperation))]
[JsonSerializable(typeof(EaCloudSaveState))]
internal sealed partial class EaJsonContext : JsonSerializerContext;
