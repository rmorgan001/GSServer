using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using GS.Server.SkyTelescope;
using GS.Simulator;
using GS.SkyWatcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    /// <summary>
    /// RA is sidereal time less hour angle, so a position is only as good as the time it is paired with
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class PositionTimeTests
    {
        [TestMethod]
        public void SimulatorPositionTimeIsWhenTheAxisWasThere()
        {
            const double rate = 1.0; // degrees per second, so 1 ms of timing error is 0.001 degrees
            MountQueue.Start();
            try
            {
                MountQueue.GetCommandResult(new CmdAxisTracking(MountQueue.NewId, Axis.Axis1, rate));
                Thread.Sleep(200);

                var offsets = new List<double>();
                for (var i = 0; i < 40; i++)
                {
                    Thread.Sleep(7 + i % 11); // drift against the simulator's own tick
                    MountQueue.GetCommandResult(new CmdAxesSteps(MountQueue.NewId));
                    var degrees = MountQueue.Steps[0] / 36000;
                    var seconds = TimeSpan.FromTicks(MountQueue.StepsTime.Ticks).TotalSeconds;
                    offsets.Add(seconds - degrees / rate);
                }

                // A steadily tracking axis gives the same start time from every sample
                var spreadMs = (offsets.Max() - offsets.Min()) * 1000;
                Assert.IsTrue(spreadMs < 1.7, $"Position and time disagree by {spreadMs:F1} ms");
            }
            finally
            {
                MountQueue.Stop();
            }
        }

        [TestMethod]
        public void SerialPositionTimeIsTheMiddleOfTheAxis1Exchange()
        {
            // axis 1 answers quickly, axis 2 slowly
            var port = new DelayedReplyPort((command, n) => new[]
            {
                command[2] == '1' ? Tuple.Create(20, "=E80380") : Tuple.Create(150, "=D00780")
            });
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });
            try
            {
                var before = GS.Principles.HiResDateTime.UtcNow;
                SkyQueue.GetCommandResult(new SkyUpdateSteps(SkyQueue.NewId));

                var lagMs = (SkyQueue.StepsTime - before).TotalMilliseconds;
                Assert.IsTrue(lagMs >= 0 && lagMs < 80, $"Time stamped {lagMs:F1} ms after the poll started");
            }
            finally
            {
                SkyQueue.Stop();
            }
        }

        [TestMethod]
        public void RightAscensionUsesSiderealTimeOfTheSample()
        {
            // SkyServer creates an ASCOM Util as it loads, which needs the ASCOM Platform installed
            if (Type.GetTypeFromProgID("ASCOM.Utilities.Util") == null)
            {
                Assert.Inconclusive("Needs the ASCOM Platform to be installed");
            }

            CheckRightAscensionUsesSampleTime();
        }

        // Kept apart so that nothing from ASCOM is loaded on a machine without it
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckRightAscensionUsesSampleTime()
        {
            // Set up what connecting to the simulator would: the mount type and its steps per degree
            SkySettings.Mount = MountType.Simulator;
            typeof(SkyServer).GetProperty("FactorStep", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(null, new[] { 36000.0, 36000.0 });
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            SkyServer.SetSteps(new[] { 100000.0, 100000.0 }, time);
            var first = SkyServer.RightAscension;
            SkyServer.SetSteps(new[] { 100000.0, 100000.0 }, time.AddSeconds(10));
            var second = SkyServer.RightAscension;

            // Same hour angle 10 s later: RA has advanced by 10 sidereal-rate seconds
            var advance = ((second - first + 36) % 24 - 12) * 3600;
            Assert.AreEqual(10.027, advance, 0.001);
        }
    }
}
