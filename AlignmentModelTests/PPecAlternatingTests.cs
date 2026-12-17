using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using GS.Shared.Transport;
using GS.SkyWatcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    /// <summary>
    /// Mount stand-in that holds its own pPEC state from :W1 commands and reports it in the capability reply
    /// </summary>
    internal sealed class PPecMountPort : ISerialPort
    {
        private const string PPecOnCommand = ":W1020000";
        private const string PPecOffCommand = ":W1030000";

        private readonly object _lock = new object();
        private readonly List<string> _written = new List<string>();
        private string _reply = string.Empty;

        public PPecMountPort(bool pPecOn)
        {
            PPecOn = pPecOn;
        }

        public bool PPecOn { get; private set; }

        /// <summary>
        /// Reply pPEC commands with "invalid pPEC model" and leave the state alone
        /// </summary>
        public bool RejectPPec { get; set; }

        public string[] PPecCommandsAfter(int count)
        {
            lock (_lock) { return _written.Skip(count).Where(c => c.StartsWith(":W1")).ToArray(); }
        }

        public int WrittenCount
        {
            get { lock (_lock) { return _written.Count; } }
        }

        public int ReadTimeout => 200;
        public bool IsOpen => true;
        public void Open() { }
        public void Dispose() { }
        public void DiscardOutBuffer() { }

        public void DiscardInBuffer()
        {
            lock (_lock) { _reply = string.Empty; }
        }

        public string ReadExisting()
        {
            lock (_lock)
            {
                var reply = _reply;
                _reply = string.Empty;
                return reply;
            }
        }

        public void Write(string data)
        {
            lock (_lock)
            {
                var command = data.Trim();
                _written.Add(command);
                _reply = ReplyFor(command) + "\r";
            }
        }

        private string ReplyFor(string command)
        {
            if (command == PPecOnCommand || command == PPecOffCommand)
            {
                if (RejectPPec) return "!8";
                PPecOn = command == PPecOnCommand;
                return "=";
            }

            switch (command[1])
            {
                case 'q': return PPecOn ? "=220000" : "=020000"; // pPEC on flag, pPEC supported flag
                case 'e': return "=032D04";
                case 'a': return "=00B289";
                case 'b': return "=0024F4";
                case 'g': return "=10";
                case 's': return "=00C800";
                case 'c': return "=AC0D00";
                case 'j': return "=000080";
                case 'f': return "=101";
                default: return "=";
            }
        }
    }

    [TestClass]
    [DoNotParallelize]
    public class PPecAlternatingTests
    {
        private static readonly FieldInfo Subscribers = typeof(SkyQueue).GetField(nameof(SkyQueue.StaticPropertyChanged), BindingFlags.Static | BindingFlags.NonPublic);
        private object _others;

        [TestInitialize]
        public void Initialize()
        {
            // Once another test has loaded SkyServer it listens to the queue too, and it can't run without the app
            _others = Subscribers.GetValue(null);
            Subscribers.SetValue(null, null);
        }

        [TestCleanup]
        public void Cleanup()
        {
            SkyQueue.Stop();
            Subscribers.SetValue(null, _others);
        }

        private static void Run(ISkyCommand command)
        {
            SkyQueue.GetCommandResult(command);
            Assert.IsTrue(command.Successful, command.Exception?.Message);
        }

        /// <summary>
        /// Connects in the same order as the server, capabilities are read before any pPEC setting is applied
        /// </summary>
        private static void Connect(PPecMountPort port)
        {
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });
            Run(new SkyLoadDefaultMountSettings(SkyQueue.NewId));
            Run(new SkySetAlternatingPPec(SkyQueue.NewId, true));
            Run(new SkyAxisSlew(SkyQueue.NewId, AxisId.Axis1, 15.041 / 3600));
        }

        private static void SetPPec(bool on)
        {
            Run(new SkySetPPec(SkyQueue.NewId, AxisId.Axis1, on));
        }

        /// <returns>pPEC commands sent during an RA pulse</returns>
        private static string[] PulseRa(PPecMountPort port)
        {
            var before = port.WrittenCount;
            using (var started = new ManualResetEventSlim())
            {
                Run(new SkyAxisPulse(SkyQueue.NewId, AxisId.Axis1, 0.002, 100, 0, CancellationToken.None, started));
                Assert.IsTrue(started.Wait(5000), "pulse did not start");
                Assert.IsTrue(SpinWait.SpinUntil(() => !SkyQueue.IsPulseGuidingRa, 5000), "pulse did not finish");
            }

            return port.PPecCommandsAfter(before);
        }

        [TestMethod]
        public void RaPulseDoesNotSwitchPPecBackOn()
        {
            var port = new PPecMountPort(true);
            Connect(port);
            SetPPec(false);

            var sent = PulseRa(port);

            Assert.AreEqual(0, sent.Length, string.Join(" ", sent));
            Assert.IsFalse(port.PPecOn);
        }

        [TestMethod]
        public void RaPulseAlternatesPPecSwitchedOnAfterConnect()
        {
            var port = new PPecMountPort(false);
            Connect(port);
            SetPPec(true);

            var sent = PulseRa(port);

            CollectionAssert.AreEqual(new[] { ":W1030000", ":W1020000" }, sent);
            Assert.IsTrue(port.PPecOn);
        }

        [TestMethod]
        public void RejectedPPecCommandDoesNotChangeAlternating()
        {
            var port = new PPecMountPort(false);
            Connect(port);
            port.RejectPPec = true;
            SetPPec(true);
            port.RejectPPec = false;

            var sent = PulseRa(port);

            Assert.AreEqual(0, sent.Length, string.Join(" ", sent));
        }
    }
}
