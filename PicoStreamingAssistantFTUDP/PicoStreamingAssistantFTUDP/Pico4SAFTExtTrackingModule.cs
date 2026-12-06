using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Pico4SAFTExtTrackingModule.BlendshapeScaler;
using Pico4SAFTExtTrackingModule.PacketLogger;
using Pico4SAFTExtTrackingModule.PicoConnectors;
using Pico4SAFTExtTrackingModule.PicoConnectors.ConfigChecker;
using Pico4SAFTExtTrackingModule.PicoConnectors.ProgramChecker;
using VRCFaceTracking;
using VRCFaceTracking.Core.Library;
using VRCFaceTracking.Core.Params.Data;
using VRCFaceTracking.Core.Params.Expressions;

namespace Pico4SAFTExtTrackingModule;

public sealed partial class Pico4SAFTExtTrackingModule : ExtTrackingModule, IDisposable
{
    private static readonly TimeSpan s_connectRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_updateRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_streamSilenceThreshold = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly LogThrottle _log;
    private readonly Func<IPicoConnector?> _connectorFactory;

    private int _disposed;
    private IPicoConnector? _connector;
    private IBlendshapeScaler? _scaler;
    private PacketLogger<PxrFTInfo>? _logger;

    private string? _activeProcessName;
    private long? _connectFailedAt;
    private long? _updateFailedAt;
    private long? _lastSampleAt;
    private bool _waitingForStreamerLogged;
    private bool _receivedAnySample;
    private bool _streamSilent;
    private long _consecutiveUpdateFailures;

    public static readonly string LoggerPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VRCFaceTracking",
        "PICOLogs.csv");

    public (bool Eye, bool Expression) TrackingState = (false, false);

    public override (bool SupportsEye, bool SupportsExpression) Supported { get; } = (true, true);

    public Pico4SAFTExtTrackingModule() : this(null, null)
    {
    }

    public Pico4SAFTExtTrackingModule(IPicoConnector? connector, IBlendshapeScaler? scaler)
        : this(connector, scaler, null, null)
    {
    }

    internal Pico4SAFTExtTrackingModule(
        IPicoConnector? connector,
        IBlendshapeScaler? scaler,
        Func<IPicoConnector?>? connectorFactory,
        TimeProvider? timeProvider)
    {
        _connector = connector;
        _scaler = scaler;
        _time = timeProvider ?? TimeProvider.System;
        _log = new LogThrottle(() => Logger, _time);
        _connectorFactory = connectorFactory ?? (() => ConnectorFactory.Build(
            _log.Throttled,
            new ProcessRunningProgramChecker(),
            new ConfigChecker(_log.Throttled)));
    }

    public override (bool eyeSuccess, bool expressionSuccess) Initialize(bool eyeAvailable, bool expressionAvailable)
    {
        TrackingState = (eyeAvailable, expressionAvailable);
        if ((!eyeAvailable && !expressionAvailable) || Volatile.Read(ref _disposed) != 0)
        {
            LogWarningNoData(_log.Immediate);
            return (false, false);
        }

        _scaler ??= new FileBlendshapeScalerFactory().Build(_log.Immediate);

#if FILE_LOG
        if (Volatile.Read(ref _logger) is null)
        {
            var packetLogger = PicoDataLoggerFactory.Build(LoggerPath, _log.Immediate);
            if (Interlocked.CompareExchange(ref _logger, packetLogger, null) is null)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    Interlocked.Exchange(ref _logger, null)?.Dispose();
                else
                    LogFileLogPath(_log.Immediate, LoggerPath);
            }
            else
            {
                packetLogger.Dispose();
            }
        }
#endif

        ModuleInformation.Name = "Pico 4 Pro / Enterprise";
        if (ModuleInformation.StaticImages is null or { Count: 0 })
        {
            if (typeof(Pico4SAFTExtTrackingModule).Assembly.GetManifestResourceStream("pico-hmd.png") is { } stream)
                ModuleInformation.StaticImages = [stream];
        }
        else if (ModuleInformation.StaticImages[0] is { CanSeek: true } existing)
        {
            existing.Position = 0;
        }

        if (!TrackingState.Eye)
            LogEyeReady(_log.Immediate);
        if (!TrackingState.Expression)
            LogExpressionReady(_log.Immediate);

        return TrackingState;
    }

    private bool TryConnect()
    {
        if (_connectFailedAt is { } failedAt && _time.GetElapsedTime(failedAt) < s_connectRetryDelay)
        {
            Thread.Sleep(100);
            return false;
        }

        IPicoConnector? candidate = null;
        try
        {
            candidate = _connectorFactory();
            if (candidate is null)
            {
                if (!_waitingForStreamerLogged)
                {
                    _waitingForStreamerLogged = true;
                    LogWaitingForStreamer(_log.Immediate);
                }
            }
            else
            {
                string processName = candidate.GetProcessName();
                if (Volatile.Read(ref _disposed) == 0 && candidate.Connect())
                {
                    _activeProcessName = processName;
                    Interlocked.Exchange(ref _connector, candidate);
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        ResetConnector();
                        return false;
                    }

                    _connectFailedAt = null;
                    _waitingForStreamerLogged = false;
                    _receivedAnySample = false;
                    _streamSilent = false;
                    _lastSampleAt = null;
                    _log.FlushAll();
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_log.Throttled, ex);
        }

        SafeTeardown(candidate);
        if (Volatile.Read(ref _disposed) == 0)
        {
            _connectFailedAt = _time.GetTimestamp();
            Thread.Sleep(100);
        }
        return false;
    }

    private void ResetConnector() => SafeTeardown(Interlocked.Exchange(ref _connector, null));

    private void SafeTeardown(IPicoConnector? connector)
    {
        if (connector is null)
            return;

        try { connector.Teardown(); }
        catch (Exception ex) { LogCleanupFailed(_log.Throttled, ex); }
    }

    private void HandleUpdateFailure(Exception ex, bool receiving)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _consecutiveUpdateFailures++;
        if (receiving)
        {
            LogReceiveStageFailed(_log.Throttled, ex);
            ResetConnector();
        }
        else
        {
            LogProcessingStageFailed(_log.Throttled, ex);
        }

        _updateFailedAt = _time.GetTimestamp();
    }

    private void UpdateEye(ReadOnlySpan<float> pxrShape, ref UnifiedSingleEyeData left, ref UnifiedSingleEyeData right)
    {
        Debug.Assert(_scaler is not null);

        // to be tested, not entirely sure how Pxr blink/squint will translate to Openness.
        left.Openness = _scaler.EyeExpressionShapeScale(1f - pxrShape[(int)BlendShapeIndex.EyeBlink_L], EyeExpressions.EyeOpennessLeft);
        right.Openness = _scaler.EyeExpressionShapeScale(1f - pxrShape[(int)BlendShapeIndex.EyeBlink_R], EyeExpressions.EyeOpennessRight);

        left.Gaze.x = _scaler.EyeExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeLookIn_L] - pxrShape[(int)BlendShapeIndex.EyeLookOut_L], EyeExpressions.EyeXGazeLeft);
        left.Gaze.y = _scaler.EyeExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeLookUp_L] - pxrShape[(int)BlendShapeIndex.EyeLookDown_L], EyeExpressions.EyeYGazeLeft);

        right.Gaze.x = _scaler.EyeExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeLookOut_R] - pxrShape[(int)BlendShapeIndex.EyeLookIn_R], EyeExpressions.EyeXGazeRight);
        right.Gaze.y = _scaler.EyeExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeLookUp_R] - pxrShape[(int)BlendShapeIndex.EyeLookDown_R], EyeExpressions.EyeYGazeRight);
    }

    private void UpdateEyeExpression(ReadOnlySpan<float> pxrShape, Span<UnifiedExpressionShape> unifiedShape)
    {
        Debug.Assert(_scaler is not null);

        #region Brow Shapes
        unifiedShape[(int)UnifiedExpressions.BrowInnerUpLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowInnerUp], UnifiedExpressions.BrowInnerUpLeft);
        unifiedShape[(int)UnifiedExpressions.BrowInnerUpRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowInnerUp], UnifiedExpressions.BrowInnerUpRight);
        unifiedShape[(int)UnifiedExpressions.BrowOuterUpLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowOuterUp_L], UnifiedExpressions.BrowOuterUpLeft);
        unifiedShape[(int)UnifiedExpressions.BrowOuterUpRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowOuterUp_R], UnifiedExpressions.BrowOuterUpRight);
        unifiedShape[(int)UnifiedExpressions.BrowLowererLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowDown_L], UnifiedExpressions.BrowLowererLeft);
        unifiedShape[(int)UnifiedExpressions.BrowPinchLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowDown_L], UnifiedExpressions.BrowPinchLeft);
        unifiedShape[(int)UnifiedExpressions.BrowLowererRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowDown_R], UnifiedExpressions.BrowLowererRight);
        unifiedShape[(int)UnifiedExpressions.BrowPinchRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.BrowDown_R], UnifiedExpressions.BrowPinchRight);
        #endregion
        #region Eye Shapes
        unifiedShape[(int)UnifiedExpressions.EyeSquintLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeSquint_L], UnifiedExpressions.EyeSquintLeft);
        unifiedShape[(int)UnifiedExpressions.EyeSquintRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeSquint_R], UnifiedExpressions.EyeSquintRight);
        unifiedShape[(int)UnifiedExpressions.EyeWideLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeWide_L], UnifiedExpressions.EyeWideLeft);
        unifiedShape[(int)UnifiedExpressions.EyeWideRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.EyeWide_R], UnifiedExpressions.EyeWideRight);
        #endregion
    }

    private void UpdateExpression(ReadOnlySpan<float> pxrShape, Span<UnifiedExpressionShape> unifiedShape)
    {
        // TODO: Map Viseme shapes onto face shapes.
        Debug.Assert(_scaler is not null);

        #region Jaw
        unifiedShape[(int)UnifiedExpressions.JawOpen].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.JawOpen], UnifiedExpressions.JawOpen);
        unifiedShape[(int)UnifiedExpressions.JawLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.JawLeft], UnifiedExpressions.JawLeft);
        unifiedShape[(int)UnifiedExpressions.JawRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.JawRight], UnifiedExpressions.JawRight);
        unifiedShape[(int)UnifiedExpressions.JawForward].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.JawForward], UnifiedExpressions.JawForward);
        unifiedShape[(int)UnifiedExpressions.MouthClosed].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthClose], UnifiedExpressions.MouthClosed);
        #endregion
        #region Cheek
        unifiedShape[(int)UnifiedExpressions.CheekPuffLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.CheekPuff], UnifiedExpressions.CheekPuffLeft);
        unifiedShape[(int)UnifiedExpressions.CheekPuffRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.CheekPuff], UnifiedExpressions.CheekPuffRight);
        unifiedShape[(int)UnifiedExpressions.CheekSquintLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.CheekSquint_L], UnifiedExpressions.CheekSquintLeft);
        unifiedShape[(int)UnifiedExpressions.CheekSquintRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.CheekSquint_R], UnifiedExpressions.CheekSquintRight);
        #endregion
        #region Nose
        unifiedShape[(int)UnifiedExpressions.NoseSneerLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.NoseSneer_L], UnifiedExpressions.NoseSneerLeft);
        unifiedShape[(int)UnifiedExpressions.NoseSneerRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.NoseSneer_R], UnifiedExpressions.NoseSneerRight);
        #endregion
        #region Mouth
        unifiedShape[(int)UnifiedExpressions.MouthUpperUpLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthUpperUp_L], UnifiedExpressions.MouthUpperUpLeft);
        unifiedShape[(int)UnifiedExpressions.MouthUpperUpRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthUpperUp_R], UnifiedExpressions.MouthUpperUpRight);
        unifiedShape[(int)UnifiedExpressions.MouthLowerDownLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthLowerDown_L], UnifiedExpressions.MouthLowerDownLeft);
        unifiedShape[(int)UnifiedExpressions.MouthLowerDownRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthLowerDown_R], UnifiedExpressions.MouthLowerDownRight);
        unifiedShape[(int)UnifiedExpressions.MouthFrownLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFrown_L], UnifiedExpressions.MouthFrownLeft);
        unifiedShape[(int)UnifiedExpressions.MouthFrownRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFrown_R], UnifiedExpressions.MouthFrownRight);
        unifiedShape[(int)UnifiedExpressions.MouthDimpleLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthDimple_L], UnifiedExpressions.MouthDimpleLeft);
        unifiedShape[(int)UnifiedExpressions.MouthDimpleRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthDimple_R], UnifiedExpressions.MouthDimpleRight);
        unifiedShape[(int)UnifiedExpressions.MouthUpperLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthLeft], UnifiedExpressions.MouthUpperLeft);
        unifiedShape[(int)UnifiedExpressions.MouthLowerLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthLeft], UnifiedExpressions.MouthLowerLeft);
        unifiedShape[(int)UnifiedExpressions.MouthUpperRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRight], UnifiedExpressions.MouthUpperRight);
        unifiedShape[(int)UnifiedExpressions.MouthLowerRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRight], UnifiedExpressions.MouthLowerRight);
        unifiedShape[(int)UnifiedExpressions.MouthPressLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPress_L], UnifiedExpressions.MouthPressLeft);
        unifiedShape[(int)UnifiedExpressions.MouthPressRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPress_R], UnifiedExpressions.MouthPressRight);
        unifiedShape[(int)UnifiedExpressions.MouthRaiserLower].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthShrugLower], UnifiedExpressions.MouthRaiserLower);
        unifiedShape[(int)UnifiedExpressions.MouthRaiserUpper].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthShrugUpper], UnifiedExpressions.MouthRaiserUpper);
        unifiedShape[(int)UnifiedExpressions.MouthCornerPullLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthSmile_L], UnifiedExpressions.MouthCornerPullLeft);
        unifiedShape[(int)UnifiedExpressions.MouthCornerSlantLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthSmile_L], UnifiedExpressions.MouthCornerSlantLeft);
        unifiedShape[(int)UnifiedExpressions.MouthCornerPullRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthSmile_R], UnifiedExpressions.MouthCornerPullRight);
        unifiedShape[(int)UnifiedExpressions.MouthCornerSlantRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthSmile_R], UnifiedExpressions.MouthCornerSlantRight);
        unifiedShape[(int)UnifiedExpressions.MouthStretchLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthStretch_L], UnifiedExpressions.MouthStretchLeft);
        unifiedShape[(int)UnifiedExpressions.MouthStretchRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthStretch_R], UnifiedExpressions.MouthStretchRight);
        #endregion
        #region Lip
        unifiedShape[(int)UnifiedExpressions.LipFunnelUpperLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFunnel], UnifiedExpressions.LipFunnelUpperLeft);
        unifiedShape[(int)UnifiedExpressions.LipFunnelUpperRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFunnel], UnifiedExpressions.LipFunnelUpperRight);
        unifiedShape[(int)UnifiedExpressions.LipFunnelLowerLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFunnel], UnifiedExpressions.LipFunnelLowerLeft);
        unifiedShape[(int)UnifiedExpressions.LipFunnelLowerRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthFunnel], UnifiedExpressions.LipFunnelLowerRight);
        unifiedShape[(int)UnifiedExpressions.LipPuckerUpperLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPucker], UnifiedExpressions.LipPuckerUpperLeft);
        unifiedShape[(int)UnifiedExpressions.LipPuckerUpperRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPucker], UnifiedExpressions.LipPuckerUpperRight);
        unifiedShape[(int)UnifiedExpressions.LipPuckerLowerLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPucker], UnifiedExpressions.LipPuckerLowerLeft);
        unifiedShape[(int)UnifiedExpressions.LipPuckerLowerRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthPucker], UnifiedExpressions.LipPuckerLowerRight);
        unifiedShape[(int)UnifiedExpressions.LipSuckUpperLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRollUpper], UnifiedExpressions.LipSuckUpperLeft);
        unifiedShape[(int)UnifiedExpressions.LipSuckUpperRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRollUpper], UnifiedExpressions.LipSuckUpperRight);
        unifiedShape[(int)UnifiedExpressions.LipSuckLowerLeft].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRollLower], UnifiedExpressions.LipSuckLowerLeft);
        unifiedShape[(int)UnifiedExpressions.LipSuckLowerRight].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.MouthRollLower], UnifiedExpressions.LipSuckLowerRight);
        #endregion
        #region Tongue
        unifiedShape[(int)UnifiedExpressions.TongueOut].Weight = _scaler.UnifiedExpressionShapeScale(pxrShape[(int)BlendShapeIndex.TongueOut], UnifiedExpressions.TongueOut);
        #endregion
    }

    public override void Update()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _log.FlushDueSummaries();

        bool inBackoff = false;
        if (_updateFailedAt is { } failedAt)
        {
            if (_time.GetElapsedTime(failedAt) < s_updateRetryDelay)
                inBackoff = true;
            else
                _updateFailedAt = null;
        }

        if (Status != ModuleState.Active || inBackoff)
        {
            if (_lastSampleAt is not null)
                _lastSampleAt = _time.GetTimestamp();

            Thread.Sleep(100);
            return;
        }

        IPicoConnector? connector = Volatile.Read(ref _connector);
        if (connector is null)
        {
            if (!TryConnect())
                return;

            connector = Volatile.Read(ref _connector);
            if (connector is null)
                return;
        }

        ReadOnlySpan<float> pxrShape;
        try
        {
            pxrShape = connector.GetBlendShapes();
        }
        catch (Exception ex)
        {
            HandleUpdateFailure(ex, receiving: true);
            return;
        }

        if (pxrShape.IsEmpty)
        {
            if (_receivedAnySample && !_streamSilent &&
                _lastSampleAt is { } lastSample &&
                _time.GetElapsedTime(lastSample) >= s_streamSilenceThreshold)
            {
                _streamSilent = true;
                LogStreamPaused(_log.Immediate, _activeProcessName ?? "PICO");
            }
            return;
        }

        long now = _time.GetTimestamp();
        if (!_receivedAnySample)
        {
            _receivedAnySample = true;
            if (_activeProcessName is not null)
                LogReceivingData(_log.Immediate, _activeProcessName);
        }
        else if (_streamSilent)
        {
            _streamSilent = false;
            LogStreamResumed(_log.Immediate, _activeProcessName ?? "PICO");
        }
        _lastSampleAt = now;

        try
        {
            if (Volatile.Read(ref _logger) is { } packetLogger)
            {
                // PacketLogger#UpdateValue expects PxrFTInfo while IPicoConnector exposes only weights
                PxrFTInfo data = PicoDataLoggerHelper.FillPxrFTInfo(pxrShape);
                packetLogger.UpdateValue(data);
            }

            Span<UnifiedExpressionShape> unifiedShape = UnifiedTracking.Data.Shapes;

            if (TrackingState.Eye)
            {
                ref var pLeft = ref UnifiedTracking.Data.Eye.Left;
                ref var pRight = ref UnifiedTracking.Data.Eye.Right;
                UpdateEye(pxrShape, ref pLeft, ref pRight);
                UpdateEyeExpression(pxrShape, unifiedShape);
            }

            if (TrackingState.Expression)
                UpdateExpression(pxrShape, unifiedShape);

            if (_consecutiveUpdateFailures > 0)
            {
                long failures = _consecutiveUpdateFailures;
                _consecutiveUpdateFailures = 0;
                _updateFailedAt = null;
                _log.FlushAll();
                LogUpdateRecovered(_log.Immediate, failures);
            }
        }
        catch (Exception ex)
        {
            HandleUpdateFailure(ex, receiving: false);
        }
    }

    public override void Teardown() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            ResetConnector();
            Interlocked.Exchange(ref _logger, null)?.Dispose();
        }
        finally
        {
            _log.FlushAll(clear: true);
        }

        GC.SuppressFinalize(this);
    }

    [LoggerMessage(LogLevel.Information, "Using {path} path for PICO logs.")]
    private static partial void LogFileLogPath(ILogger logger, string path);

    [LoggerMessage(LogLevel.Information, "Eye tracking already in use, disabling eye data.")]
    private static partial void LogEyeReady(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Expression Tracking already in use, disabling expression data.")]
    private static partial void LogExpressionReady(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "No data is usable, skipping initialization.")]
    private static partial void LogWarningNoData(ILogger logger);

    [LoggerMessage(LogLevel.Information, "No PICO streaming app detected yet; waiting for PICO Connect, Business Streaming, or Streaming Assistant.")]
    private static partial void LogWaitingForStreamer(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Receiving face tracking data from {process}.")]
    private static partial void LogReceivingData(ILogger logger, string process);

    [LoggerMessage(LogLevel.Information, "No face tracking data from {process} for 5s; keeping UDP listener active.")]
    private static partial void LogStreamPaused(ILogger logger, string process);

    [LoggerMessage(LogLevel.Information, "Face tracking data resumed from {process}.")]
    private static partial void LogStreamResumed(ILogger logger, string process);

    [LoggerMessage(LogLevel.Information, "Face tracking recovered after {count} failed update(s).")]
    private static partial void LogUpdateRecovered(ILogger logger, long count);

    [LoggerMessage(LogLevel.Warning, "Service discovery or connection attempt failed; retrying in 5s.")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Face tracking receive failed; rebuilding UDP listener in 1s.")]
    private static partial void LogReceiveStageFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Error, "Face tracking processing failed; keeping UDP listener and retrying in 1s.")]
    private static partial void LogProcessingStageFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Failed to close previous PICO connector cleanly; continuing recovery.")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception);
}
