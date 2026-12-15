using System;
using AB9ActiveShifter.Output;

namespace AB9ActiveShifter.Core
{
    /// <summary>
    /// Owns the selected output independently of base acquisition. All driver work stays
    /// behind IGearOutput, so reconnect, ownership checks and replacement can use a fake.
    /// The caller supplies time and whether a fresh base position permits publishing.
    ///
    /// It also owns the sequential pulse, because a pulse means something only on the connection
    /// it was pressed on. A shift made while the output is down is dropped rather than queued, and
    /// every acquisition, loss, release or replacement forgets the pulse in flight: a reconnect
    /// republishes the gear that is held, never a stroke the game did not see.
    /// </summary>
    public sealed class GearOutputConnection
    {
        // The pulse buttons sit ABOVE every gear button (the highest is 8, 7+R's reverse) so
        // no game binding can mean two things. On buttons 1/2 they collided with 1st and 2nd
        // gear: a game still carrying H-pattern bindings would read an upshift pulse as
        // "engage 1st", at any speed.
        public const int SequentialUpButton = 9;
        public const int SequentialDownButton = 10;

        // A pending press exists so that re-firing the same button leaves a gap a 60 Hz game
        // poll can actually see - an off-and-on inside one tick reads as one long press.
        private const int PulseRefireGapMs = 20;

        private const int HealthCheckMs = 1000;
        private readonly Func<EngineConfig, IGearOutput> _factory;
        private readonly RetryBackoff _retry = new RetryBackoff(1000, 2000, 5000, 15000);
        private EngineConfig _config;
        private long _nextHealthAtMs;
        private int _pulseButton;
        private int _pulsePending;
        private long _pulseOffAtMs;
        private long _pulseOnAtMs;

        public GearOutputConnection(Func<EngineConfig, IGearOutput> factory)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        public IGearOutput Output { get; private set; }

        public void RestartClock()
        {
            _retry.Reset();
            _nextHealthAtMs = 0;
        }

        public bool Configure(EngineConfig config)
        {
            bool changed = GearOutputConfig.OutputChanged(_config, config);
            if (changed) Disconnect();
            _config = config;
            return changed;
        }

        /// <returns>True when a connection was acquired this call.</returns>
        public bool Poll(long nowMs, bool canPublish, int heldButton)
        {
            if (_config == null) return false;
            if (Output == null) Output = _factory(_config);
            bool wasConnected = Output.IsConnected;
            (Output as IServicedGearOutput)?.Service();
            // A nonblocking UDP handshake may finish between retry attempts.
            if (!wasConnected && Output.IsConnected) return Acquired(nowMs, canPublish, heldButton);
            if (Output.IsConnected && nowMs >= _nextHealthAtMs)
            {
                _nextHealthAtMs = nowMs + HealthCheckMs;
                Output.CheckConnection();
            }
            if (!Output.IsConnected) ForgetPulse();
            if (Output.IsConnected || !_retry.Due(nowMs)) return false;
            if (!Output.Connect())
            {
                _retry.Failed(nowMs);
                return false;
            }
            return Acquired(nowMs, canPublish, heldButton);
        }

        private bool Acquired(long nowMs, bool canPublish, int heldButton)
        {
            _retry.Succeeded();
            _nextHealthAtMs = nowMs + HealthCheckMs;
            ForgetPulse();
            if (canPublish) Output.SetGear(heldButton);
            return true;
        }

        /// <summary>
        /// Runs the sequential button pulse, once per engine tick. A fresh shift presses its button
        /// and schedules the release; re-firing a button that is still down releases it first and
        /// delays the next press by a gap long enough for a game's input poll to observe. Nothing
        /// is recorded while the output is down, so a shift the game could not see cannot arrive
        /// after the next handshake as one nobody made.
        /// </summary>
        public void StepPulse(long nowMs, int shift, int pulseMs)
        {
            if (Output == null || !Output.IsConnected)
            {
                ForgetPulse();
                return;
            }

            int hold = Math.Max(PulseRefireGapMs, pulseMs);

            if (shift != 0)
            {
                int button = shift > 0 ? SequentialUpButton : SequentialDownButton;

                if (_pulseButton == button)
                {
                    Output.SetButton(button, false);
                    _pulseButton = 0;
                    _pulsePending = button;
                    _pulseOnAtMs = nowMs + PulseRefireGapMs;
                }
                else
                {
                    if (_pulseButton != 0) Output.SetButton(_pulseButton, false);
                    _pulseButton = button;
                    _pulsePending = 0;
                    _pulseOffAtMs = nowMs + hold;
                    Output.SetButton(button, true);
                }
                return;
            }

            if (_pulsePending != 0 && nowMs >= _pulseOnAtMs)
            {
                _pulseButton = _pulsePending;
                _pulsePending = 0;
                _pulseOffAtMs = nowMs + hold;
                Output.SetButton(_pulseButton, true);
            }
            else if (_pulseButton != 0 && nowMs >= _pulseOffAtMs)
            {
                Output.SetButton(_pulseButton, false);
                _pulseButton = 0;
            }
        }

        /// <summary>Releases a pulse that is still down and forgets one that is still pending.</summary>
        public void ReleasePulse()
        {
            if (_pulseButton != 0 && Output != null) Output.SetButton(_pulseButton, false);
            ForgetPulse();
        }

        /// <summary>Clears every button. A pulse in flight is forgotten, never resumed afterwards.</summary>
        public void ReleaseAll()
        {
            ForgetPulse();
            if (Output != null) Output.ReleaseAll();
        }

        public void Disconnect()
        {
            ForgetPulse();
            if (Output != null) Output.Disconnect();
            Output = null;
            RestartClock();
        }

        private void ForgetPulse()
        {
            _pulseButton = 0;
            _pulsePending = 0;
        }
    }
}
