using Microsoft.Extensions.Logging;

namespace Pico4SAFTExtTrackingModule.PicoConnectors;

/// <summary>
/// Placeholder connector when PICO Connect or Business Streaming 2.x is not configured to use the legacy UDP protocol.
/// </summary>
public sealed partial class PicoConnectConnector(ILogger logger, PicoPrograms program) : IPicoConnector
{
    public PicoConnectConnector(ILogger logger) : this(logger, PicoPrograms.PicoConnect)
    {
    }

    public bool Connect()
    {
        string processName = GetProcessName();
        LogUnsupportedProtocol(processName, $"%APPDATA%\\{processName}\\settings.json");
        return false;
    }

    public ReadOnlySpan<float> GetBlendShapes() => [];

    public string GetProcessName() =>
        program == PicoPrograms.BusinessStreaming ? "Business Streaming" : "PICO Connect";

    void IPicoConnector.Teardown()
    {
    }

    [LoggerMessage(
        LogLevel.Warning,
        "{process} is not configured for legacy face tracking. Set \"faceTrackingTransferProtocol\": 2 under \"lab\" in '{configPath}' and restart {process}. See https://docs.vrcft.io/docs/hardware/vr/pico/pico4pe")]
    private partial void LogUnsupportedProtocol(string process, string configPath);
}
