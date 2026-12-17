using System.Text.Json.Serialization;
using MailArch.Core.Web;

namespace MailArch.Capture;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 64)]
[JsonSerializable(typeof(CaptureJob))]
[JsonSerializable(typeof(CaptureMeta))]
[JsonSerializable(typeof(CaptureProgress))]
[JsonSerializable(typeof(CaptureDone))]
[JsonSerializable(typeof(TorCheck))]
internal sealed partial class Json : JsonSerializerContext;

/// <summary>The answer from check.torproject.org/api/ip.</summary>
internal sealed class TorCheck
{
    [JsonPropertyName("IsTor")] public bool IsTor { get; set; }
    [JsonPropertyName("IP")] public string? IP { get; set; }
}
