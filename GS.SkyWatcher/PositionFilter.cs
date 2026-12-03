/* Copyright(C) 2019-2026 Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
using System;

namespace GS.SkyWatcher
{
    /// <summary>
    /// Rejects axis position reads that are further from the last good read than the axes could have moved
    /// </summary>
    public sealed class PositionFilter
    {
        private const double MinRate = 5.0;      // degrees per second, GoTo speed is set by the mount and can exceed the setting
        private const double RateMargin = 2.0;   // multiplier on the maximum rate
        private const double FixedMargin = 1.0;  // degrees, covers timing jitter between reads
        private const int ConfirmCount = 3;      // rejected reads that agree with each other before they are believed

        private struct Sample
        {
            public double X;
            public double Y;
            public TimeSpan Time;
        }

        private readonly object _lock = new object();
        private Sample? _good;
        private Sample _rejected;
        private int _rejectCount;

        /// <summary>
        /// Maximum slew rate in degrees per second
        /// </summary>
        public double MaxRate { get; set; }

        /// <summary>
        /// The last accepted position in degrees, NaN if there is none
        /// </summary>
        public double LastX
        {
            get { lock (_lock) { return _good?.X ?? double.NaN; } }
        }

        /// <summary>
        /// The last accepted position in degrees, NaN if there is none
        /// </summary>
        public double LastY
        {
            get { lock (_lock) { return _good?.Y ?? double.NaN; } }
        }

        /// <summary>
        /// Checks a position read of both axes
        /// </summary>
        /// <param name="x">Axis 1 in degrees</param>
        /// <param name="y">Axis 2 in degrees</param>
        /// <param name="time">Time of the read from a clock that never goes backwards</param>
        /// <returns>True if the read can be used</returns>
        public bool Accept(double x, double y, TimeSpan time)
        {
            lock (_lock)
            {
                var sample = new Sample { X = x, Y = y, Time = time };
                if (_good == null || Reachable(_good.Value, sample))
                {
                    Keep(sample);
                    return true;
                }

                // A position that keeps being read is real, otherwise one bad baseline would block every later read
                _rejectCount = _rejectCount > 0 && Reachable(_rejected, sample) ? _rejectCount + 1 : 1;
                _rejected = sample;
                if (_rejectCount < ConfirmCount) { return false; }

                Keep(sample);
                return true;
            }
        }

        /// <summary>
        /// Forget the last good read, used when the position is set or the mount reconnects
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                _good = null;
                _rejectCount = 0;
            }
        }

        private void Keep(Sample sample)
        {
            _good = sample;
            _rejectCount = 0;
        }

        private bool Reachable(Sample from, Sample to)
        {
            var limit = Math.Max(MaxRate, MinRate) * RateMargin * (to.Time - from.Time).TotalSeconds + FixedMargin;
            return Math.Abs(to.X - from.X) <= limit && Math.Abs(to.Y - from.Y) <= limit;
        }
    }
}
