using System.Text.Json.Serialization;

namespace Crimson.Providers.Ea;

[JsonSerializable(typeof(EaSession))]
[JsonSerializable(typeof(EaCatalogSnapshot))]
[JsonSerializable(typeof(EaInstalledGame[]))]
[JsonSerializable(typeof(EaInstallManager.PendingOperation))]
internal sealed partial class EaJsonContext : JsonSerializerContext;
