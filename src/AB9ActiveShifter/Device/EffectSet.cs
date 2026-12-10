using System;
using AB9ActiveShifter.Core;
using SharpDX;
using SharpDX.DirectInput;

namespace AB9ActiveShifter.Device
{
    /// <summary>
    /// The DirectInput effects for the gate and optional global base conditions. Created and downloaded
    /// once, started once, and from then on only their type-specific parameters are
    /// rewritten - restarting an effect every tick would audibly stutter and floods the
    /// device's USB pipe.
    ///
    /// "Off" is expressed as a zero coefficient or zero magnitude rather than stopping the
    /// effect, for the same reason.
    /// </summary>
    public sealed class EffectSet : IDisposable
    {
        /// <summary>Smallest constant-force change worth a device write.</summary>
        private const int ConstantDeadband = 30;

        private const int MaxStrikes = 3;

        private readonly Joystick _joystick;
        private readonly bool _pairedAxes;
        private readonly int _conditionYIndex;

        private Effect _springX;
        private Effect _springY;
        private Effect _constantX;
        private Effect _constantY;
        private Effect _damper;
        private Effect _friction;
        private Effect _inertia;

        private EffectParameters _pSpringX;
        private EffectParameters _pSpringY;
        private EffectParameters _pConstantX;
        private EffectParameters _pConstantY;
        private EffectParameters _pDamper;
        private EffectParameters _pFriction;
        private EffectParameters _pInertia;

        // Held so the arrays the ConditionSets reference are the ones being mutated.
        private readonly Condition[] _condX;
        private readonly Condition[] _condY;
        private readonly ConstantForce _forceX = new ConstantForce();
        private readonly ConstantForce _forceY = new ConstantForce();

        private SpringPreset _lastSpringX;
        private SpringPreset _lastSpringY;
        private bool _springsPrimed;
        private int _lastConstantX;
        private int _lastConstantY;

        // Until the first write lands there is no "last" anything to compare against; priming
        // must be an explicit flag rather than a sentinel value.
        private bool _constantXPrimed;
        private bool _constantYPrimed;

        /// <summary>Which axis won the last contended tick, so the other goes next.</summary>
        private bool _lastContendedWriteWasY;

        private int _lastDamper = -1;
        private int _lastFriction = -1;
        private int _lastInertia = -1;

        private int _strikes;

        public bool HasDamper { get; private set; }
        public bool HasFriction { get { return _friction != null; } }
        public bool HasInertia { get { return _inertia != null; } }

        /// <summary>Consecutive parameter-update failures. The engine reopens the device at 3.</summary>
        public int Strikes { get { return _strikes; } }

        public bool IsFaulted { get { return _strikes >= MaxStrikes; } }

        /// <summary>What the last failed write meant, as far as the driver would say.</summary>
        public DeviceFault LastFault { get; private set; }

        private EffectSet(Joystick joystick, bool pairedAxes)
        {
            _joystick = joystick;
            _pairedAxes = pairedAxes;
            _conditionYIndex = new ForceAxisLayout(pairedAxes, true).ConditionIndex;
            _condX = new Condition[pairedAxes ? 2 : 1];
            _condY = new Condition[pairedAxes ? 2 : 1];
        }

        public static EffectSet Create(Joystick joystick, int damperCoefficient, out string error)
        {
            var set = new EffectSet(joystick, WineAb9PortDiscovery.IsWine);
            try
            {
                set.Build(damperCoefficient);
                error = null;
                return set;
            }
            catch (Exception ex)
            {
                error = "Could not create force feedback effects: " + ex.Message;
                set.Dispose();
                return null;
            }
        }

        private void Build(int damperCoefficient)
        {
            if (_pairedAxes) Log.Info("Wine FFB transport: explicit X/Y vectors and separate X/Y condition slots.");
            _pSpringX = BuildConditionParameters(JoystickOffset.X, _condX);
            _springX = CreateAndStart(EffectGuid.Spring, _pSpringX);

            _pSpringY = BuildConditionParameters(JoystickOffset.Y, _condY);
            _springY = CreateAndStart(EffectGuid.Spring, _pSpringY);

            _pConstantX = BuildConstantParameters(JoystickOffset.X, _forceX);
            _constantX = CreateAndStart(EffectGuid.ConstantForce, _pConstantX);

            _pConstantY = BuildConstantParameters(JoystickOffset.Y, _forceY);
            _constantY = CreateAndStart(EffectGuid.ConstantForce, _pConstantY);

            // These conditions are optional: unsupported types must not prevent the virtual
            // gate from working. Try both axes, then Y alone on native Windows. Wine must
            // keep explicit X/Y slots even for a Y-only condition; never fall back to slot 0.
            HasDamper = TryBuildOptionalCondition(EffectGuid.Damper, "damper", damperCoefficient,
                out _damper, out _pDamper);
            _lastDamper = damperCoefficient;
            TryBuildOptionalCondition(EffectGuid.Friction, "friction", 0, out _friction, out _pFriction);
            _lastFriction = 0;
            TryBuildOptionalCondition(EffectGuid.Inertia, "inertia", 0, out _inertia, out _pInertia);
            _lastInertia = 0;
        }

        private bool TryBuildOptionalCondition(Guid guid, string name, int coefficient,
            out Effect effect, out EffectParameters parameters)
        {
            return TryBuildCondition(guid, name, coefficient, true, out effect, out parameters)
                || (!_pairedAxes && TryBuildCondition(guid, name, coefficient, false, out effect, out parameters));
        }

        private bool TryBuildCondition(Guid guid, string name, int coefficient, bool bothAxes,
            out Effect effect, out EffectParameters parameters)
        {
            effect = null;
            parameters = null;
            try
            {
                int axisCount = bothAxes ? 2 : 1;
                var conditions = new Condition[axisCount];
                for (int i = 0; i < axisCount; i++)
                {
                    conditions[i] = new Condition
                    {
                        Offset = 0,
                        PositiveCoefficient = coefficient,
                        NegativeCoefficient = coefficient,
                        PositiveSaturation = GateGeometry.ForceMax,
                        NegativeSaturation = GateGeometry.ForceMax,
                        DeadBand = 0
                    };
                }

                parameters = new EffectParameters
                {
                    Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                    Duration = -1,
                    SamplePeriod = 0,
                    Gain = GateGeometry.ForceMax,
                    TriggerButton = -1,
                    TriggerRepeatInterval = 0,
                    StartDelay = 0,
                    Envelope = null,
                    Parameters = new ConditionSet { Conditions = conditions }
                };

                parameters.Axes = bothAxes
                    ? new[] { (int)JoystickOffset.X, (int)JoystickOffset.Y }
                    : new[] { (int)JoystickOffset.Y };
                parameters.Directions = bothAxes ? new[] { 1, 1 } : new[] { 1 };

                effect = CreateAndStart(guid, parameters);

                if (!bothAxes) Log.Warn("Two-axis " + name + " unavailable; applying it to the Y axis only.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Debug(name + " creation failed (bothAxes=" + bothAxes + "): " + ex.Message);
                DisposeEffect(ref effect);
                parameters = null;
                return false;
            }
        }

        private EffectParameters BuildConditionParameters(JoystickOffset axis, Condition[] conditions)
        {
            var layout = new ForceAxisLayout(_pairedAxes, axis == JoystickOffset.Y);
            // The other axis stays an all-zero condition, including its saturations. Wine's
            // evdev adapter indexes these slots in physical X/Y order, not rgdwAxes order.
            conditions[layout.ConditionIndex] = new Condition
            {
                Offset = 0,
                PositiveCoefficient = 0,
                NegativeCoefficient = 0,
                PositiveSaturation = GateGeometry.ForceMax,
                NegativeSaturation = GateGeometry.ForceMax,
                DeadBand = 0
            };

            var p = new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                Duration = -1,
                SamplePeriod = 0,
                Gain = GateGeometry.ForceMax,
                TriggerButton = -1,
                TriggerRepeatInterval = 0,
                StartDelay = 0,
                Envelope = null,
                Parameters = new ConditionSet { Conditions = conditions }
            };
            p.Axes = layout.Axes;
            p.Directions = layout.Directions;
            return p;
        }

        private EffectParameters BuildConstantParameters(JoystickOffset axis, ConstantForce force)
        {
            force.Magnitude = 0;
            var layout = new ForceAxisLayout(_pairedAxes, axis == JoystickOffset.Y);

            var p = new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                Duration = -1,
                SamplePeriod = 0,
                Gain = GateGeometry.ForceMax,
                TriggerButton = -1,
                TriggerRepeatInterval = 0,
                StartDelay = 0,
                Envelope = null,
                Parameters = force
            };
            p.Axes = layout.Axes;
            p.Directions = layout.Directions;
            return p;
        }

        private Effect CreateAndStart(Guid guid, EffectParameters parameters)
        {
            Effect effect;
            try
            {
                effect = new Effect(_joystick, guid, parameters);
            }
            catch (SharpDXException)
            {
                // Some drivers reject -1 for an infinite duration; retry with a long finite one.
                parameters.Duration = int.MaxValue;
                effect = new Effect(_joystick, guid, parameters);
            }

            try
            {
                effect.Start(1, EffectPlayFlags.None);
                return effect;
            }
            catch
            {
                effect.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Pushes a frame to the device, skipping writes that would not change the feel.
        /// Springs are written only when the preset actually changes (a few times a second
        /// at most).
        ///
        /// At most ONE constant-force write goes out per call. A SetParameters lands on the
        /// device's 1 ms USB frame, measured at 1.0 ms per write on this base, so two writes
        /// serialise into 2 ms - and that wait sits in the wall-rendering path, where delay
        /// behaves as negative damping. One write per tick keeps each write's data fresh at
        /// the loop rate; when both axes want the pipe they alternate, and the axis that is
        /// actively ringing against a wall - typically the only dirty one - gets every tick.
        /// </summary>
        public void Apply(ForceFrame frame, long nowMs)
        {
            if (IsFaulted) return;

            bool ok = true;

            if (!_springsPrimed || !frame.SpringX.Equals(_lastSpringX))
            {
                if (WriteCondition(_springX, _pSpringX, _condX, 0, frame.SpringX, "springX"))
                    _lastSpringX = frame.SpringX;
                else ok = false;
            }

            if (!_springsPrimed || !frame.SpringY.Equals(_lastSpringY))
            {
                if (WriteCondition(_springY, _pSpringY, _condY, _conditionYIndex, frame.SpringY, "springY"))
                    _lastSpringY = frame.SpringY;
                else ok = false;
            }

            _springsPrimed = ok;

            bool wantX = !_constantXPrimed || WantsConstantWrite(frame.ConstantX, _lastConstantX);
            bool wantY = !_constantYPrimed || WantsConstantWrite(frame.ConstantY, _lastConstantY);

            if (wantX && wantY)
            {
                _lastContendedWriteWasY = !_lastContendedWriteWasY;
                if (_lastContendedWriteWasY) wantX = false;
                else wantY = false;
            }

            if (wantX)
            {
                if (WriteConstant(_constantX, _pConstantX, _forceX, frame.ConstantX, "constantX"))
                {
                    _lastConstantX = frame.ConstantX;
                    _constantXPrimed = true;
                }
                else ok = false;
            }

            if (wantY)
            {
                if (WriteConstant(_constantY, _pConstantY, _forceY, frame.ConstantY, "constantY"))
                {
                    _lastConstantY = frame.ConstantY;
                    _constantYPrimed = true;
                }
                else ok = false;
            }

            if (_damper != null && frame.DamperCoefficient != _lastDamper)
            {
                if (WriteScalarCondition(_damper, _pDamper, frame.DamperCoefficient, "damper", false))
                    _lastDamper = frame.DamperCoefficient;
                else ok = false;
            }

            if (_friction != null && frame.FrictionCoefficient != _lastFriction)
            {
                if (WriteScalarCondition(_friction, _pFriction, frame.FrictionCoefficient, "friction", true))
                    _lastFriction = frame.FrictionCoefficient;
                else ok = false;
            }

            if (_inertia != null && frame.InertiaCoefficient != _lastInertia)
            {
                if (WriteScalarCondition(_inertia, _pInertia, frame.InertiaCoefficient, "inertia", true))
                    _lastInertia = frame.InertiaCoefficient;
                else ok = false;
            }

            if (ok)
            {
                _strikes = 0;
                LastFault = DeviceFault.Unknown;
            }
        }

        private static bool WantsConstantWrite(int value, int last)
        {
            if (value == last) return false;

            // Always land exactly on zero: leaving a residual force running is the one
            // failure mode that is felt in the hand.
            if (value == 0) return true;

            return Math.Abs(value - last) >= ConstantDeadband;
        }

        private bool WriteCondition(Effect effect, EffectParameters parameters, Condition[] conditions,
                                    int index, SpringPreset preset, string name)
        {
            conditions[index].Offset = preset.Offset;
            conditions[index].PositiveCoefficient = preset.PositiveCoefficient;
            conditions[index].NegativeCoefficient = preset.NegativeCoefficient;
            conditions[index].PositiveSaturation = preset.PositiveSaturation;
            conditions[index].NegativeSaturation = preset.NegativeSaturation;
            conditions[index].DeadBand = preset.DeadBand;

            return SetParameters(effect, parameters, name);
        }

        private bool WriteScalarCondition(Effect effect, EffectParameters parameters, int coefficient,
            string name, bool capSaturation)
        {
            var set = parameters.Parameters as ConditionSet;
            if (set == null || set.Conditions == null) return true;

            for (int i = 0; i < set.Conditions.Length; i++)
            {
                set.Conditions[i].PositiveCoefficient = coefficient;
                set.Conditions[i].NegativeCoefficient = coefficient;
                if (capSaturation)
                {
                    set.Conditions[i].PositiveSaturation = coefficient;
                    set.Conditions[i].NegativeSaturation = coefficient;
                }
            }

            return SetParameters(effect, parameters, name);
        }

        private bool WriteConstant(Effect effect, EffectParameters parameters, ConstantForce force,
                                   int magnitude, string name)
        {
            force.Magnitude = magnitude;
            return SetParameters(effect, parameters, name);
        }

        private bool SetParameters(Effect effect, EffectParameters parameters, string name)
        {
            if (effect == null) return true;

            try
            {
                effect.SetParameters(parameters,
                    EffectParameterFlags.TypeSpecificParameters | EffectParameterFlags.NoRestart);
                return true;
            }
            catch (SharpDXException)
            {
                try
                {
                    effect.SetParameters(parameters, EffectParameterFlags.TypeSpecificParameters);
                    return true;
                }
                catch (SharpDXException ex)
                {
                    _strikes++;

                    // Losing exclusive access may surface on the next force write rather than
                    // the position poll. Preserve that distinction so the engine can honor the
                    // user's automatic-retake preference when it reconnects.
                    LastFault = DeviceFaults.Classify(ex.HResult);

                    Log.ErrorThrottled("effect-" + name,
                        "Failed to update " + name + " (strike " + _strikes + " of " + MaxStrikes + ")", ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// Whether the device still holds these effects, asked of the effects themselves rather
        /// than of the device's summary flags.
        ///
        /// It exists to corroborate <c>DIGFFS_EMPTY</c> before anyone acts on it. That flag is the
        /// device's own claim to be holding no effects, and on this base it is not trustworthy:
        /// the same driver reports <c>DIGFFS_STOPPED</c> as its ordinary resting state, which is
        /// why <see cref="ForceOutputHealth.Idle"/> exists at all. Measured on the rig: the base
        /// set Empty and held it for forty minutes, with no other fault flag, while producing
        /// force perfectly - so a recovery keyed on the flag alone would have torn down working
        /// effects once a second for as long as the base felt like saying it.
        ///
        /// Querying an effect's status is the direct question, because DirectInput answers
        /// <c>DIERR_NOTDOWNLOADED</c> for an effect the device is no longer holding. Anything else
        /// going wrong is read as "still there": the cost of believing a false alarm is force
        /// dropping out under a hand that had it, and the cost of missing a real one is a message
        /// nobody gets for a fault they can already feel.
        /// </summary>
        public bool AnyStillDownloaded()
        {
            return IsDownloaded(_springX) || IsDownloaded(_springY) || IsDownloaded(_constantX)
                   || IsDownloaded(_constantY) || IsDownloaded(_damper)
                   || IsDownloaded(_friction) || IsDownloaded(_inertia);
        }

        private static bool IsDownloaded(Effect effect)
        {
            if (effect == null) return false;

            try
            {
                EffectStatus ignored = effect.Status;
                return true;
            }
            catch (SharpDXException ex)
            {
                return ex.ResultCode != ResultCode.NotDownloaded;
            }
            catch (Exception)
            {
                return true;
            }
        }

        public void StopAll()
        {
            StopEffect(_springX);
            StopEffect(_springY);
            StopEffect(_constantX);
            StopEffect(_constantY);
            StopEffect(_damper);
            StopEffect(_friction);
            StopEffect(_inertia);
        }

        private static void StopEffect(Effect effect)
        {
            if (effect == null) return;
            try { effect.Stop(); } catch { }
        }

        public void Dispose()
        {
            StopAll();
            DisposeEffect(ref _springX);
            DisposeEffect(ref _springY);
            DisposeEffect(ref _constantX);
            DisposeEffect(ref _constantY);
            DisposeEffect(ref _damper);
            DisposeEffect(ref _friction);
            DisposeEffect(ref _inertia);
        }

        private static void DisposeEffect(ref Effect effect)
        {
            if (effect == null) return;
            try { effect.Dispose(); } catch { }
            effect = null;
        }
    }
}
