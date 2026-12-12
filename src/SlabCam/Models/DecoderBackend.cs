using System.Text.Json.Serialization;

namespace SlabCam.Models;

/// <summary>Where ffmpeg decodes the phone's compressed video stream.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DecoderBackend>))]
public enum DecoderBackend
{
    /// <summary>Pick the fastest backend this machine supports for the active codec.</summary>
    [JsonStringEnumMemberName("auto")]
    Auto,

    /// <summary>NVIDIA NVDEC through CUDA (H.264, H.265 and AV1 on Ampere or newer).</summary>
    [JsonStringEnumMemberName("cuda")]
    Cuda,

    /// <summary>VA-API render node (Linux; Intel/AMD, usually without AV1 on older GPUs).</summary>
    [JsonStringEnumMemberName("vaapi")]
    Vaapi,

    /// <summary>Direct3D 11 video decoding (Windows).</summary>
    [JsonStringEnumMemberName("d3d11va")]
    D3D11va,

    /// <summary>Software decoding with slice threading (no frame-threading delay).</summary>
    [JsonStringEnumMemberName("cpu")]
    Cpu,
}
