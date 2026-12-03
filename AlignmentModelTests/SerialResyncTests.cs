using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using GS.Shared.Transport;
using GS.SkyWatcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    /// <summary>
    /// Serial port stand-in. Each write can queue replies, each arriving a set time after that write, so a reply
    /// to an earlier command can be made to turn up after a later one has been sent
    /// </summary>
    internal sealed class DelayedReplyPort : ISerialPort
    {
        private sealed class Reply
        {
            public long DueMs;
            public string Text;
        }

        private readonly object _lock = new object();
        private readonly List<Reply> _pending = new List<Reply>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<string, int, Tuple<int, string>[]> _script;
        private readonly List<string> _written = new List<string>();

        /// <param name="script">command and zero based write number in, delays in ms and replies out</param>
        public DelayedReplyPort(Func<string, int, Tuple<int, string>[]> script)
        {
            _script = script;
        }

        public string[] Written
        {
            get { lock (_lock) { return _written.ToArray(); } }
        }

        public int ReadTimeout => 200;
        public bool IsOpen => true;
        public void Open() { }
        public void Dispose() { }

        public void Write(string data)
        {
            lock (_lock)
            {
                var command = data.Trim();
                var replies = _script(command, _written.Count);
                _written.Add(command);
                foreach (var reply in replies)
                {
                    _pending.Add(new Reply { DueMs = _clock.ElapsedMilliseconds + reply.Item1, Text = reply.Item2 + "\r" });
                }
            }
        }

        public string ReadExisting()
        {
            lock (_lock)
            {
                var due = TakeDue();
                return string.Concat(due.Select(r => r.Text));
            }
        }

        public void DiscardInBuffer()
        {
            lock (_lock) { TakeDue(); } // only what has already arrived can be discarded
        }

        public void DiscardOutBuffer() { }

        private List<Reply> TakeDue()
        {
            var now = _clock.ElapsedMilliseconds;
            var due = _pending.Where(r => r.DueMs <= now).OrderBy(r => r.DueMs).ToList();
            foreach (var reply in due) { _pending.Remove(reply); }
            return due;
        }
    }

    [TestClass]
    [DoNotParallelize]
    public class SerialResyncTests
    {
        private const string Axis1Reply = "=E80380"; // 1000 steps
        private const string Axis2Reply = "=D00780"; // 2000 steps
        private const int LateDelay = 20;            // the late reply lands just after the next write
        private const int NormalDelay = 70;

        private static Tuple<int, string> After(int ms, string reply) => Tuple.Create(ms, reply);

        private static Tuple<int, string>[] Replies(params Tuple<int, string>[] replies) => replies;

        /// <summary>
        /// The reply to write number <paramref name="late"/> misses its read timeout and only turns up after the
        /// following write, just ahead of that write's own reply
        /// </summary>
        private static DelayedReplyPort PortWithLateReply(int late)
        {
            string held = null;
            return new DelayedReplyPort((command, n) =>
            {
                if (n == late)
                {
                    held = ReplyFor(command);
                    return Replies();
                }

                return n == late + 1
                    ? Replies(After(LateDelay, held), After(NormalDelay, ReplyFor(command)))
                    : Replies(After(NormalDelay, ReplyFor(command))); // replies stay in the order sent
            });
        }

        private static string ReplyFor(string command)
        {
            if (command.StartsWith(":j1")) return Axis1Reply;
            if (command.StartsWith(":j2")) return Axis2Reply;
            if (command.StartsWith(":f")) return "=101";
            return "=";
        }

        private static string Send(int axis, string cmd)
        {
            var command = new SkyCmdToMount(SkyQueue.NewId, axis, cmd, null, "true");
            return (string)SkyQueue.GetCommandResult(command).Result;
        }

        [TestCleanup]
        public void Cleanup()
        {
            SkyQueue.Stop();
        }

        [TestMethod]
        public void LateReplyIsNotReadAsTheOtherAxis()
        {
            var port = PortWithLateReply(0);
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });

            // both queued up front so the second is sent the moment the first returns
            var first = new SkyCmdToMount(SkyQueue.NewId, 1, "j", null, "true");
            var second = new SkyCmdToMount(SkyQueue.NewId, 2, "j", null, "true");
            var axis1 = (string)SkyQueue.GetCommandResult(first).Result;
            var axis2 = (string)SkyQueue.GetCommandResult(second).Result;

            Assert.AreEqual(Axis1Reply, axis1);
            Assert.AreEqual(Axis2Reply, axis2);
        }

        [TestMethod]
        public void PollAfterATimeoutDoesNotPublishSwappedSteps()
        {
            // The first :j2 reply is late, the poll gives up and the next poll follows at once
            var port = PortWithLateReply(1);
            var published = new List<double[]>();
            System.ComponentModel.PropertyChangedEventHandler handler = (s, e) =>
            {
                if (e.PropertyName == "Steps") published.Add(SkyQueue.Steps);
            };
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });
            // Once another test has loaded SkyServer it listens to the queue too, and it can't run without the app
            var subscribers = typeof(SkyQueue).GetField(nameof(SkyQueue.StaticPropertyChanged), BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(subscribers);
            var others = subscribers.GetValue(null);
            subscribers.SetValue(null, handler);
            try
            {
                var first = new SkyUpdateSteps(SkyQueue.NewId);
                var second = new SkyUpdateSteps(SkyQueue.NewId);
                var third = new SkyUpdateSteps(SkyQueue.NewId);
                SkyQueue.GetCommandResult(first);
                SkyQueue.GetCommandResult(second);
                SkyQueue.GetCommandResult(third);
            }
            finally
            {
                subscribers.SetValue(null, others);
            }

            Assert.IsTrue(published.Count > 0, "no positions were published");
            foreach (var steps in published)
            {
                Assert.AreEqual(1000d, steps[0]);
                Assert.AreEqual(2000d, steps[1]);
            }
        }

        [TestMethod]
        public void ReplyOfTheWrongShapeIsRetriedNotReturnedAsAPosition()
        {
            var port = new DelayedReplyPort((c, n) => Replies(After(LateDelay, n == 0 ? "=" : ReplyFor(c))));
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });

            Assert.AreEqual(Axis1Reply, Send(1, "j"));
            Assert.AreEqual(2, port.Written.Length);
        }

        [TestMethod]
        public void MotionCommandIsNotSentAgainBecauseOfASecondReply()
        {
            var port = PortWithLateReply(0);
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });

            Assert.AreEqual("=", Send(1, "J"));
            Assert.AreEqual(2, port.Written.Length); // original and one retry
        }
    }

    [TestClass]
    public class SerialOverUdpPortTests
    {
        private static string ReadFor(ISerialPort port, int ms)
        {
            var result = new StringBuilder();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                result.Append(port.ReadExisting());
                Thread.Sleep(5);
            }
            return result.ToString();
        }

        private static void WithPort(Action<SerialOverUdpPort, Action<string>> test)
        {
            using (var mount = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var port = new SerialOverUdpPort((IPEndPoint)mount.Client.LocalEndPoint, TimeSpan.FromSeconds(2)))
            {
                port.Open();
                port.Write(":j1\r");
                var host = new IPEndPoint(IPAddress.Any, 0);
                mount.Receive(ref host);
                test(port, reply =>
                {
                    var bytes = Encoding.ASCII.GetBytes(reply);
                    mount.Send(bytes, bytes.Length, host);
                });
            }
        }

        [TestMethod]
        public void ReplyIsReadOnlyOnce()
        {
            WithPort((port, reply) =>
            {
                reply("=E80380\r");
                Assert.AreEqual("=E80380\r", ReadFor(port, 200));
            });
        }

        [TestMethod]
        public void DiscardInBufferDropsAnUnreadReply()
        {
            WithPort((port, reply) =>
            {
                reply("=E80380\r");
                Thread.Sleep(100);
                port.DiscardInBuffer();
                Assert.AreEqual(string.Empty, ReadFor(port, 100));
            });
        }
    }

    [TestClass]
    public class PositionFilterTests
    {
        // axis values in degrees from the user session log
        private const double X = 37.102;
        private const double Y = 153.832;

        private static PositionFilter Primed()
        {
            var filter = new PositionFilter { MaxRate = 3.4 };
            Assert.IsTrue(filter.Accept(X, Y, TimeSpan.Zero));
            return filter;
        }

        private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

        [TestMethod]
        public void SwappedReadsAreRejected()
        {
            var filter = Primed();
            Assert.IsFalse(filter.Accept(Y * 1.5, Y, At(0.3)));
            Assert.IsTrue(filter.Accept(X, Y, At(0.6)));
            Assert.IsFalse(filter.Accept(X, X / 1.5, At(0.9)));
            Assert.IsTrue(filter.Accept(X, Y, At(1.2)));
        }

        [TestMethod]
        public void SlewAtFullSpeedIsAccepted()
        {
            var filter = Primed();
            for (var i = 1; i <= 10; i++)
            {
                Assert.IsTrue(filter.Accept(X + i * 1.5, Y - i * 1.5, At(i * 0.3)));
            }
        }

        [TestMethod]
        public void NewPositionIsAcceptedOnceItRepeats()
        {
            var filter = Primed();
            Assert.IsFalse(filter.Accept(90, 90, At(0.3)));
            Assert.IsFalse(filter.Accept(90, 90, At(0.6)));
            Assert.IsTrue(filter.Accept(90, 90, At(0.9)));
        }

        [TestMethod]
        public void RejectedReadsThatDisagreeAreNeverAccepted()
        {
            var filter = Primed();
            for (var i = 1; i <= 8; i++)
            {
                Assert.IsFalse(filter.Accept(i % 2 == 0 ? 230.748 : 300, Y, At(i * 0.1)));
            }
        }

        [TestMethod]
        public void ResetAcceptsAnyPosition()
        {
            var filter = Primed();
            filter.Reset();
            Assert.IsTrue(filter.Accept(0, 90, At(0.3)));
        }
    }

    [TestClass]
    public class LimitDebounceTests
    {
        [TestMethod]
        public void OneBadSampleDoesNotStopTrackingHoweverOftenItIsChecked()
        {
            var limit = new GS.Server.SkyTelescope.LimitDebounce();
            Assert.IsFalse(limit.Confirm(true, 10, false));
            Assert.IsFalse(limit.Confirm(true, 10, false));
            Assert.IsFalse(limit.Confirm(false, 11, false));
            Assert.IsFalse(limit.Confirm(true, 12, false));
        }

        [TestMethod]
        public void TwoSamplesInARowConfirmTheLimit()
        {
            var limit = new GS.Server.SkyTelescope.LimitDebounce();
            Assert.IsFalse(limit.Confirm(true, 10, false));
            Assert.IsTrue(limit.Confirm(true, 11, false));
            Assert.IsTrue(limit.Confirm(true, 11, false));
        }

        [TestMethod]
        public void WhileSlewingOneSampleIsEnough()
        {
            var limit = new GS.Server.SkyTelescope.LimitDebounce();
            Assert.IsTrue(limit.Confirm(true, 10, true));
        }
    }
}
