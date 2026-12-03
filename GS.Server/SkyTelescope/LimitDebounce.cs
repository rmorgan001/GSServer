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
namespace GS.Server.SkyTelescope
{
    /// <summary>
    /// Confirms an exceeded limit only when it is seen on two position samples in a row
    /// </summary>
    public sealed class LimitDebounce
    {
        private readonly object _lock = new object();
        private long? _firstSample;

        /// <param name="exceeded">The limit is exceeded on this sample</param>
        /// <param name="sample">Number of the position sample checked, checking a sample again does not count twice</param>
        /// <param name="immediate">Act on a single sample</param>
        /// <returns>True if the limit should be acted on</returns>
        public bool Confirm(bool exceeded, long sample, bool immediate)
        {
            lock (_lock)
            {
                if (!exceeded)
                {
                    _firstSample = null;
                    return false;
                }

                if (_firstSample == null) { _firstSample = sample; }
                return immediate || sample != _firstSample;
            }
        }

        public void Reset()
        {
            lock (_lock) { _firstSample = null; }
        }
    }
}
