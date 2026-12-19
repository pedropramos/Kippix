using System;

namespace KippixOverlay
{
    /// <summary>
    /// Tracks one button's presses and releases so callers can require a double press without handling timestamps themselves.
    /// A press followed by a release arms the first tap; a second press within the window completes the double press.
    /// Callers drive it with their own timestamps and button masks, which keeps it independent of controllers and UI timers.
    /// </summary>
    internal sealed class DoublePressDetector
    {
        /// <summary>Default pause allowed between the first release and the second press.</summary>
        public const int DefaultWindowMs = 500;

        private readonly ushort button;
        private readonly double windowMs;
        private bool pressPending;
        private bool pendingIsSecond;
        private DateTime lastTapAt = DateTime.MinValue;

        public DoublePressDetector(ushort button, int windowMs = DefaultWindowMs)
        {
            if (button == 0) throw new ArgumentException("A button mask is required.", nameof(button));
            if (windowMs <= 0) throw new ArgumentOutOfRangeException(nameof(windowMs));
            this.button = button;
            this.windowMs = windowMs;
        }

        /// <summary>True after this detector's button is pressed and until it is released (or reset).</summary>
        public bool Pending { get { return pressPending; } }

        public bool IsPressed(ushort pressed) { return (pressed & button) != 0; }
        public bool IsHeld(ushort held) { return (held & button) != 0; }
        public bool IsReleased(ushort released) { return (released & button) != 0; }

        /// <summary>
        /// Records a press of this detector's button. Returns true when it is the second press of a double press,
        /// i.e. it came within the window of the previous released tap. The caller then decides whether the release is needed.
        /// </summary>
        public bool Press(ushort pressed, DateTime at)
        {
            if (!IsPressed(pressed)) return false;
            bool second = !pressPending && lastTapAt != DateTime.MinValue &&
                          (at - lastTapAt).TotalMilliseconds <= windowMs;
            lastTapAt = DateTime.MinValue;
            pressPending = true;
            pendingIsSecond = second;
            return second;
        }

        /// <summary>
        /// Records the release of this detector's button. Returns true when that release completes a double press.
        /// Callers release without a controller mask (timer fallbacks) through <see cref="ReleasePending"/>.
        /// </summary>
        public bool Release(ushort released, DateTime at)
        {
            return IsReleased(released) && ReleasePending(at);
        }

        /// <summary>
        /// Releases the pending press without checking a button mask. Returns true when it completes a double press.
        /// A first tap's release is remembered as the start of a possible double press.
        /// </summary>
        public bool ReleasePending(DateTime at)
        {
            if (!pressPending) return false;
            bool second = pendingIsSecond;
            pressPending = false;
            pendingIsSecond = false;
            lastTapAt = second ? DateTime.MinValue : at;
            return second;
        }

        /// <summary>Forgets any pending press and the previous tap, cancelling a half-finished double press.</summary>
        public void Reset()
        {
            pressPending = false;
            pendingIsSecond = false;
            lastTapAt = DateTime.MinValue;
        }
    }
}
