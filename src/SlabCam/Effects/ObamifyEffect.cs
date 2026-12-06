// Adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
// https://github.com/Spu7Nix/obamify

using SlabCam.Models;

namespace SlabCam.Effects;

/// <summary>
/// Modular triggerable video effect that freezes the current camera frame, computes a fast
/// genetic pixel permutation toward Barack Obama, fluidly morphs the pixels into place, and
/// holds until toggled off.
/// </summary>
public sealed class ObamifyEffect(
    ObamifyOptions? options = null,
    TimeProvider? timeProvider = null,
    bool runSolverSynchronously = false
) : ITriggerableVideoEffect, IDisposable
{
    private enum EffectPhase
    {
        Inactive = 0,
        PendingCapture = 1,
        Solving = 2,
        Morphing = 3,
        Holding = 4,
    }

    private readonly ObamifyOptions _options = options ?? ObamifyOptions.Default;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly bool _runSolverSynchronously = runSolverSynchronously;
    private readonly object _gate = new();

    private EffectPhase _phase = EffectPhase.Inactive;
    private long _generation;
    private FrameDimensions _dims;
    private byte[] _frozenFrame = [];
    private byte[] _finalFrame = [];
    private ObamifyMorphSim? _sim;
    private CancellationTokenSource? _solveCts;
    private ObamifyTarget? _customTarget;
    private long _lastStepTimestamp;
    private bool _hasLastStep;
    private double _strength = 1.0;

    /// <summary>Obama strength in [0, 1]; read when the effect is triggered (applies to the next Obamify).</summary>
    public double Strength
    {
        get => Volatile.Read(ref _strength);
        set =>
            Volatile.Write(
                ref _strength,
                double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 1.0
            );
    }

    /// <summary>Optional custom target image (null = built-in Obama); applied on the next Obamify trigger.</summary>
    public ObamifyTarget? CustomTarget
    {
        get
        {
            lock (_gate)
                return _customTarget;
        }
        set
        {
            lock (_gate)
                _customTarget = value;
        }
    }

    public string Id => "obamify";
    public string DisplayName => "Obamify";

    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _phase != EffectPhase.Inactive;
        }
    }

    public event Action<bool>? ActiveChanged;

    public void Trigger()
    {
        bool nowActive;
        lock (_gate)
        {
            if (_phase == EffectPhase.Inactive)
            {
                _generation++;
                _phase = EffectPhase.PendingCapture;
                nowActive = true;
            }
            else
            {
                ClearStateLocked();
                nowActive = false;
            }
        }

        ActiveChanged?.Invoke(nowActive);
    }

    public void Reset()
    {
        bool changed;
        lock (_gate)
        {
            changed = _phase != EffectPhase.Inactive;
            ClearStateLocked();
        }

        if (changed)
            ActiveChanged?.Invoke(false);
    }

    public bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    )
    {
        EffectPhase phase;
        bool dimsMismatch = false;
        long gen = 0;
        byte[]? sourceRgb = null;
        byte[]? sourceYuv = null;
        CancellationTokenSource? solveCts = null;
        ObamifyOptions? solveOptions = null;
        ObamifyTarget? customTarget = null;
        ObamifyMorphSim? sim = null;
        double dt = 0.0;

        lock (_gate)
        {
            phase = _phase;
            if (phase == EffectPhase.Inactive)
                return false;

            if (phase == EffectPhase.PendingCapture)
            {
                _dims = context.Dimensions;
                int len = context.Dimensions.Yuv420Length;
                if (_frozenFrame.Length < len)
                    _frozenFrame = new byte[len];
                inputYuv420[..len].CopyTo(_frozenFrame);
                _frozenFrame.AsSpan(0, len).CopyTo(outputYuv420);

                customTarget = _customTarget;
                int gridSize = customTarget?.Size ?? _options.GridSize;
                ObamifySolver.SampleYuv420Grid(
                    _frozenFrame,
                    _dims,
                    gridSize,
                    out sourceRgb,
                    out sourceYuv
                );
                _phase = EffectPhase.Solving;
                gen = _generation;

                _solveCts?.Cancel();
                _solveCts?.Dispose();
                _solveCts = new CancellationTokenSource();
                solveCts = _solveCts;
                solveOptions = _options with
                {
                    GridSize = gridSize,
                    ProximityImportance = _options.ProximityForStrength(Strength),
                };
            }
            else if (_dims != context.Dimensions)
            {
                dimsMismatch = true;
                ClearStateLocked();
            }
            else if (phase == EffectPhase.Solving)
            {
                _frozenFrame.AsSpan(0, context.Dimensions.Yuv420Length).CopyTo(outputYuv420);
                return true;
            }
            else if (phase == EffectPhase.Morphing)
            {
                sim = _sim;
                long now = _timeProvider.GetTimestamp();
                dt = _hasLastStep
                    ? _timeProvider.GetElapsedTime(_lastStepTimestamp, now).TotalSeconds
                    : 1.0 / 30.0;
                _lastStepTimestamp = now;
                _hasLastStep = true;
            }
            else if (phase == EffectPhase.Holding)
            {
                _finalFrame.AsSpan(0, context.Dimensions.Yuv420Length).CopyTo(outputYuv420);
                return true;
            }
        }

        if (dimsMismatch)
        {
            ActiveChanged?.Invoke(false);
            return false;
        }

        if (phase == EffectPhase.PendingCapture)
        {
            FrameDimensions dimsSnapshot = context.Dimensions;
            if (_runSolverSynchronously)
            {
                RunSolve(
                    gen,
                    dimsSnapshot,
                    sourceRgb!,
                    sourceYuv!,
                    solveOptions!,
                    customTarget,
                    solveCts!.Token
                );
            }
            else
            {
                _ = Task.Run(() =>
                    RunSolve(
                        gen,
                        dimsSnapshot,
                        sourceRgb!,
                        sourceYuv!,
                        solveOptions!,
                        customTarget,
                        solveCts!.Token
                    )
                );
            }
            return true;
        }

        if (phase == EffectPhase.Morphing && sim is not null)
        {
            sim.Advance(Math.Clamp(dt, 0.0, 0.1));
            sim.RenderYuv420(outputYuv420);

            if (sim.IsSettled)
            {
                lock (_gate)
                {
                    if (_phase == EffectPhase.Morphing && ReferenceEquals(_sim, sim))
                    {
                        int len = context.Dimensions.Yuv420Length;
                        if (_finalFrame.Length < len)
                            _finalFrame = new byte[len];
                        outputYuv420[..len].CopyTo(_finalFrame);
                        _phase = EffectPhase.Holding;
                    }
                }
            }

            return true;
        }

        return false;
    }

    private void RunSolve(
        long gen,
        FrameDimensions dims,
        byte[] sourceRgb,
        byte[] sourceYuv,
        ObamifyOptions solveOptions,
        ObamifyTarget? customTarget,
        CancellationToken ct
    )
    {
        try
        {
            ObamifyTarget target = customTarget ?? ObamifyAssets.GetTarget(solveOptions.GridSize);
            int[] assignments = ObamifySolver.SolveGenetic(sourceRgb, target, solveOptions, ct);
            var sim = new ObamifyMorphSim(dims, target.Size, sourceYuv, assignments, solveOptions);

            lock (_gate)
            {
                if (
                    _generation != gen
                    || _phase != EffectPhase.Solving
                    || _dims != dims
                    || ct.IsCancellationRequested
                )
                    return;

                _sim = sim;
                _lastStepTimestamp = _timeProvider.GetTimestamp();
                _hasLastStep = true;
                _phase = EffectPhase.Morphing;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by Reset() or toggle off.
        }
        catch
        {
            bool deactivated = false;
            lock (_gate)
            {
                if (_generation == gen && _phase != EffectPhase.Inactive)
                {
                    ClearStateLocked();
                    deactivated = true;
                }
            }

            if (deactivated)
                ActiveChanged?.Invoke(false);
        }
    }

    private void ClearStateLocked()
    {
        _generation++;
        _phase = EffectPhase.Inactive;
        _sim = null;
        _lastStepTimestamp = 0;
        _hasLastStep = false;
        _solveCts?.Cancel();
        _solveCts?.Dispose();
        _solveCts = null;
    }

    public void Dispose() => Reset();
}
