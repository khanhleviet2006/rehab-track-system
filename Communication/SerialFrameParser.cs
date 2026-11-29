using System;
using System.Globalization;

namespace AngleMonitorWPF.Realtime
{
    internal struct AngleFrame
    {
        public double Angle;
        public bool Sequenced;
        public uint Boot, Sequence, Milliseconds;
    }

    // LF framing. Discard oversized lines through the next LF to regain synchronization.
    internal sealed class SerialFrameParser
    {
        private readonly char[] line = new char[96];
        private int length;
        private bool discarding;

        public void Feed(char[] buffer, int count, Action<AngleFrame> accept, Action reject)
        {
            for (int i = 0; i < count; i++)
            {
                char c = buffer[i];
                if (c == '\n')
                {
                    if (!discarding)
                    {
                        AngleFrame frame;
                        if (TryParse(new string(line, 0, length), out frame)) accept(frame);
                        else reject();
                    }
                    length = 0;
                    discarding = false;
                }
                else if (!discarding)
                {
                    if (length == line.Length)
                    {
                        discarding = true;
                        reject();
                    }
                    else line[length++] = c;
                }
            }
        }

        private static bool TryParse(string text, out AngleFrame frame)
        {
            frame = default(AngleFrame);
            text = text.Trim();
            if (text.StartsWith("ANGLE,", StringComparison.Ordinal))
            {
                var parts = text.Split(',');
                // Older framed devices have no boot ID. New firmware always supplies it.
                if (parts.Length != 4 && parts.Length != 5) return false;
                int sequence = parts.Length - 3;
                if ((sequence == 2 && !UInt(parts[1], out frame.Boot)) ||
                    !UInt(parts[sequence], out frame.Sequence) ||
                    !UInt(parts[sequence + 1], out frame.Milliseconds)) return false;
                text = parts[sequence + 2];
                frame.Sequenced = true;
            }
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out frame.Angle)
                && frame.Angle >= -180 && frame.Angle <= 180;
        }

        private static bool UInt(string text, out uint value)
        { return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value); }
    }

    internal sealed class SampleClock
    {
        private AngleFrame previous;
        private bool initialized;
        private double previousTime;

        public bool Accept(AngleFrame frame, double arrival, bool transportBreak, double gapLimit,
            out double time, out bool gap, out uint missing)
        {
            missing = 0;
            time = arrival;
            gap = initialized && (transportBreak || frame.Sequenced != previous.Sequenced);
            if (initialized && frame.Sequenced && previous.Sequenced)
            {
                uint steps = unchecked(frame.Sequence - previous.Sequence);
                uint elapsed = unchecked(frame.Milliseconds - previous.Milliseconds);
                bool reset = frame.Boot != previous.Boot ||
                    (frame.Boot == 0 && frame.Milliseconds < previous.Milliseconds &&
                     elapsed >= 0x80000000u && frame.Sequence < previous.Sequence && frame.Milliseconds < 5000);
                if (reset) gap = true;
                else
                {
                    if (steps == 0 || steps >= 0x80000000u || elapsed == 0 || elapsed >= 0x80000000u)
                        return false;
                    missing = steps - 1;
                    if (!transportBreak) time = previousTime + elapsed / 1000.0;
                    gap |= missing != 0 || elapsed / 1000.0 > gapLimit;
                }
            }
            if (initialized)
            {
                // A counter glitch or clock drift must not move the chart far
                // ahead of receiver time. Record a segment break and re-anchor.
                if (time > arrival + 0.5)
                {
                    time = arrival;
                    gap = true;
                }
                time = Math.Max(previousTime + 0.000001, time);
                gap |= time - previousTime > gapLimit;
            }
            previous = frame;
            previousTime = time;
            initialized = true;
            return true;
        }
    }
}
