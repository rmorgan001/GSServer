using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using GS.Principles;
using GS.SkyWatcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    /// <summary>
    /// The advanced command set :X10F reply carries the mount clock, which is set to UTC when the mount is initialised
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class MountClockTests
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static long Micros(DateTime utc) => (utc - Epoch).Ticks / 10;

        private static string Hex(long micros) => micros.ToString("X16");

        /// <summary>
        /// Answers :X10B with the time it was given and :X10F with positions and a mount time that is
        /// <paramref name="mountOffsetMs"/> from the PC time at the moment the command arrives
        /// </summary>
        private static DelayedReplyPort ClockPort(Func<double> mountOffsetMs, string setReply = null, int delayMs = 10)
        {
            return new DelayedReplyPort((command, n) =>
            {
                string reply = null;
                if (command.StartsWith(":X10B"))
                {
                    reply = setReply ?? "=" + command.Substring(5);
                }
                else if (command.StartsWith(":X10F"))
                {
                    var mountTime = HiResDateTime.UtcNow.AddTicks((long)(mountOffsetMs() * TimeSpan.TicksPerMillisecond));
                    reply = "=00001000" + "00002000" + Hex(Micros(mountTime));
                }
                else if (command.StartsWith(":j1")) { reply = "=E80380"; }
                else if (command.StartsWith(":j2")) { reply = "=D00780"; }
                return reply == null ? new Tuple<int, string>[0] : new[] { Tuple.Create(delayMs, reply) };
            });
        }

        private static Commands Connect(DelayedReplyPort port, bool advanced = true)
        {
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });
            var commands = new Commands();
            typeof(Commands).GetProperty(nameof(Commands.SupportAdvancedCommandSet)).SetValue(commands, advanced, null);
            commands.AllowAdvancedCommandSet = advanced;
            return commands;
        }

        private static bool SetClock(Commands commands) => (bool)typeof(Commands).GetMethod("SetMountClock", Instance).Invoke(commands, new object[] { false });

        private static bool ClockSet(Commands commands) => (bool)typeof(Commands).GetProperty("MountClockSet", Instance).GetValue(commands, null);

        private static double[] Poll(Commands commands, out DateTime time)
        {
            var poll = typeof(Commands).GetMethods(Instance)
                .First(m => m.Name == "GetAxisStepsNaN" && m.GetParameters()[0].ParameterType == typeof(DateTime).MakeByRefType());
            var args = new object[] { default(DateTime), 1 };
            var steps = (double[])poll.Invoke(commands, args);
            time = (DateTime)args[0];
            return steps;
        }

        private static void Resync(Commands commands) => typeof(Commands).GetMethod("ResyncClockIfPending", Instance).Invoke(commands, null);

        private static void ForgetLastSet(Commands commands) =>
            typeof(Commands).GetField("_lastClockSetUtc", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(commands, DateTime.MinValue);

        private static int Sets(DelayedReplyPort port) => port.Written.Count(w => w.StartsWith(":X10B"));

        [TestCleanup]
        public void Cleanup()
        {
            SkyQueue.Stop();
        }

        [TestMethod]
        public void ClockIsProbedThreeTimesThenSetToWhenTheMountReceivesIt()
        {
            var port = ClockPort(() => 0);
            var commands = Connect(port);

            var before = HiResDateTime.UtcNow;
            Assert.IsTrue(SetClock(commands));
            var after = HiResDateTime.UtcNow;

            Assert.IsTrue(ClockSet(commands));
            var sets = port.Written.Where(w => w.StartsWith(":X10B")).ToArray();
            Assert.AreEqual(4, sets.Length);
            Assert.IsTrue(sets.All(s => s.Length == 21), "time is 16 hex characters");

            var set = Convert.ToInt64(sets[3].Substring(5), 16);
            // set for the time the mount gets the command: after the probes, before the end
            Assert.IsTrue(set > Micros(before) && set < Micros(after), "the set time is the PC time while setting");
            Assert.IsTrue((set & 0xFFFF) <= 0xD900, "low 16 bits within the range the mount recommends");
        }

        [TestMethod]
        public void PositionTimeIsTheMountTime()
        {
            var port = ClockPort(() => 3);
            var commands = Connect(port);
            Assert.IsTrue(SetClock(commands));

            var steps = Poll(commands, out var time);

            Assert.AreEqual(0x1000, steps[0]);
            Assert.AreEqual(0x2000, steps[1]);
            var micros = Micros(time);
            // the reply time is a whole number of microseconds from the epoch, from the clock as sent
            Assert.AreEqual(time, Epoch.AddTicks(micros * 10));
            var now = HiResDateTime.UtcNow;
            Assert.IsTrue(Math.Abs((time - now).TotalMilliseconds - 3) < 100, "the mount time was used, 3 ms ahead of the PC when sent");
        }

        [TestMethod]
        public void MountTimeOverASecondFromThePcIsNotUsed()
        {
            var port = ClockPort(() => 5000);
            var commands = Connect(port);
            Assert.IsTrue(SetClock(commands));

            var before = HiResDateTime.UtcNow;
            Poll(commands, out var time);
            var after = HiResDateTime.UtcNow;

            Assert.IsTrue(time >= before && time <= after, "timed from the middle of the poll");
        }

        [TestMethod]
        public void RejectedSetLeavesPositionsTimedFromThePoll()
        {
            var port = ClockPort(() => 5, setReply: "!1");
            var commands = Connect(port);

            Assert.IsFalse(SetClock(commands));
            Assert.IsFalse(ClockSet(commands));

            var before = HiResDateTime.UtcNow;
            Poll(commands, out var time);
            var after = HiResDateTime.UtcNow;
            Assert.IsTrue(time >= before && time <= after, "the mount clock was not set so its time is not used");
        }

        [TestMethod]
        public void MalformedSetReplyLeavesPositionsTimedFromThePoll()
        {
            var port = ClockPort(() => 5, setReply: "=12");
            var commands = Connect(port);

            Assert.IsFalse(SetClock(commands));
            Assert.IsFalse(ClockSet(commands));
        }

        [TestMethod]
        public void DriftOver100MsResyncsOnceAndIsThenRateLimited()
        {
            var port = ClockPort(() => 300);
            var commands = Connect(port);
            Assert.IsTrue(SetClock(commands));
            Assert.AreEqual(4, Sets(port));

            // just set: the drift is seen but the clock is not set again
            Poll(commands, out _);
            Resync(commands);
            Assert.AreEqual(4, Sets(port));

            ForgetLastSet(commands);
            Poll(commands, out _);
            Resync(commands);
            Assert.AreEqual(8, Sets(port), "probes and set repeated");
            Assert.IsTrue(ClockSet(commands));

            // still drifting, but the clock was set a moment ago
            Poll(commands, out _);
            Resync(commands);
            Assert.AreEqual(8, Sets(port));
        }

        [TestMethod]
        public void DriftUnder100MsDoesNotResync()
        {
            var port = ClockPort(() => 40, delayMs: 5);
            var commands = Connect(port);
            Assert.IsTrue(SetClock(commands));
            ForgetLastSet(commands);

            Poll(commands, out _);
            Resync(commands);

            Assert.AreEqual(4, Sets(port));
        }

        [TestMethod]
        public void BasicCommandSetIsUnchanged()
        {
            var port = ClockPort(() => 0);
            var commands = Connect(port, advanced: false);

            Assert.IsFalse(SetClock(commands));
            var before = HiResDateTime.UtcNow;
            var steps = Poll(commands, out var time);
            var after = HiResDateTime.UtcNow;

            Assert.AreEqual(0, Sets(port), "no clock set");
            CollectionAssert.AreEqual(new[] { ":j1", ":j2" }, port.Written);
            Assert.AreEqual(1000d, steps[0]);
            Assert.AreEqual(2000d, steps[1]);
            Assert.IsTrue(time >= before && time <= after);
        }

        [TestMethod]
        public void SixtyFourBitHexHelpersRoundTrip()
        {
            // the example in the extended command set document
            const long micros = 0x0005D4CC446D8B80;
            var toHex = typeof(Commands).GetMethod("LongToHex64", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var fromHex = typeof(Commands).GetMethod("HexToInt64", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            Assert.AreEqual("0005D4CC446D8B80", toHex.Invoke(null, new object[] { micros }));
            Assert.AreEqual(micros, fromHex.Invoke(null, new object[] { "0005D4CC446D8B80" }));
            Assert.AreEqual(1641348670000000L, micros);
        }
    }
}
