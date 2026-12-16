using System.Text.Json.Serialization;

namespace DeltaNFD.Services;

/// <summary>Values of [Framerate] SyncLimiter in RTSS 7.3.5 and later.</summary>
public enum RtssLimiterMode { Async = 0, FrontEdgeSync = 1, BackEdgeSync = 2, NvidiaReflex = 3 }

public sealed record RtssManagementSettings(bool Enabled = false, int Fps = 120, RtssLimiterMode Mode = RtssLimiterMode.Async)
{
    [JsonIgnore]
    public bool IsValid => Fps is >= 1 and <= RtssFrameLimiterStatus.MaxFps && Enum.IsDefined(Mode);
}

public sealed record RtssFrameLimiterChange(
    [property: JsonRequired] int Fps, RtssLimiterMode? Mode, [property: JsonRequired] string Fingerprint)
{
    // Zero disables the limit and leaves the selected algorithm alone.
    public bool IsValid => Fps is >= 0 and <= RtssFrameLimiterStatus.MaxFps &&
        (Fps == 0 ? Mode is null : Mode.HasValue && Enum.IsDefined(Mode.Value)) &&
        Fingerprint is { Length: 64 } && Fingerprint.All(Uri.IsHexDigit);
}

public sealed record RtssLocationProbe
{
    public const int CurrentVersion = 1;
    public int ProtocolVersion { get; init; }
    // Verified identifies the signed program, not permission to start it or change any profile.
    public bool Verified { get; init; }
    public string Directory { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record RtssBackgroundStatus(RtssManagementSettings Settings, RtssFrameLimiterStatus? Profile, string Message);

public sealed record RtssFrameLimiterStatus
{
    // Set only by a location-aware backend; an absent field from an older version stays zero.
    public int LocationProtocolVersion { get; init; }
    public string ResolvedDirectory { get; init; } = "";
    public RtssInstallerStatus Installer { get; init; } = new();
    public const int MaxFps = 1000;

    public const string RecoveryScope = "rtss-frame-limiter";
    public string Version { get; init; } = "";
    public string Message { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public int? Fps { get; init; }
    public RtssLimiterMode? Mode { get; init; }
    public bool HasLimit { get; init; }
    public bool HasOriginalBackup { get; init; }
    public bool RecoveryPending { get; init; }
    public bool ManagementNeedsSync { get; init; }
    public string ManagementMessage { get; init; } = "";
}

public sealed record RtssFrameLimiterReconcileSnapshot
{
    public bool Complete { get; init; }
    public bool HasOriginalBackup { get; init; }
    public bool RecoveryAvailable { get; init; }
    public string RecoveryFingerprint { get; init; } = "";
    public string Summary { get; init; } = "";
    public RtssFrameLimiterStatus? Current { get; init; }
}

public sealed record RtssInstallerStatus
{
	public bool InstallationDetected { get; init; }

	public bool DetectionComplete { get; init; }

	public bool PackageReady { get; init; }

	public bool RestartRequired { get; init; }

	public string Version { get; init; } = "7.3.7";


	public string Message { get; init; } = "";

}
