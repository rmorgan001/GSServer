using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using GS.Shared;
using GS.Simulator;
using GS.SkyWatcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    /// <summary>
    /// The mount queues warn when a command has waited too long, which only works if the wait is measured
    /// from when the command was created to when the queue picked it up
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class QueueWaitTests
    {
        private const int BusyMs = 300;

        private readonly ConcurrentQueue<string> _warnings = new ConcurrentQueue<string>();
        private bool _startMonitor;

        [TestInitialize]
        public void ListenToTheMonitor()
        {
            _startMonitor = GS.Shared.Settings.StartMonitor;
            GS.Shared.Settings.StartMonitor = true;
            MonitorLog.DevicesToMonitor(MonitorDevice.Server, true);
            MonitorLog.DevicesToMonitor(MonitorDevice.Telescope, true);
            MonitorLog.CategoriesToMonitor(MonitorCategory.Mount, true);
            MonitorLog.TypesToMonitor(MonitorType.Warning, true);
            MonitorQueue.StaticPropertyChanged += OnMonitorChanged;
        }

        [TestCleanup]
        public void StopListening()
        {
            MonitorQueue.StaticPropertyChanged -= OnMonitorChanged;
            MonitorLog.DevicesToMonitor(MonitorDevice.Server, false);
            MonitorLog.DevicesToMonitor(MonitorDevice.Telescope, false);
            MonitorLog.CategoriesToMonitor(MonitorCategory.Mount, false);
            MonitorLog.TypesToMonitor(MonitorType.Warning, false);
            GS.Shared.Settings.StartMonitor = _startMonitor;
        }

        [TestMethod]
        public void SimulatorQueueReportsNoDelayWhenNothingWaits()
        {
            MountQueue.Start();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    MountQueue.GetCommandResult(new CmdAxesSteps(MountQueue.NewId));
                }

                var degraded = Degraded();
                Assert.AreEqual(0, degraded.Length, string.Join(Environment.NewLine, degraded));
            }
            finally
            {
                MountQueue.Stop();
            }
        }

        [TestMethod]
        public void SimulatorQueueReportsHowLongACommandWaited()
        {
            MountQueue.Start();
            try
            {
                MountQueue.GetCommandResult(new CmdAxesSteps(MountQueue.NewId));
                Forget();

                MountQueue.AddCommand(new BusySimulatorCommand());
                MountQueue.GetCommandResult(new CmdAxesSteps(MountQueue.NewId));

                AssertReportedWait();
            }
            finally
            {
                MountQueue.Stop();
            }
        }

        [TestMethod]
        public void SkyQueueReportsHowLongACommandWaited()
        {
            var port = new DelayedReplyPort((command, n) => new[] { Tuple.Create(5, "=000080") });
            SkyQueue.Start(port, new[] { 0, 0 }, new[] { 0.0, 0.0 });
            try
            {
                SkyQueue.GetCommandResult(new SkyUpdateSteps(SkyQueue.NewId));
                Forget();

                SkyQueue.AddCommand(new BusySkyCommand());
                SkyQueue.GetCommandResult(new SkyUpdateSteps(SkyQueue.NewId));

                AssertReportedWait();
            }
            finally
            {
                SkyQueue.Stop();
            }
        }

        private void AssertReportedWait()
        {
            var degraded = Degraded();
            Assert.AreEqual(1, degraded.Length, "Expected one warning about the command that waited");

            var wait = double.Parse(Regex.Match(degraded[0], @"QueueWait:([\d.,]+)ms").Groups[1].Value,
                NumberStyles.Number, CultureInfo.CurrentCulture);
            Assert.IsTrue(wait > BusyMs - 50 && wait < BusyMs + 500, $"Reported wait was {wait} ms");
        }

        private string[] Degraded()
        {
            Drain();
            return _warnings.Where(m => m.StartsWith("Queue performance degraded")).ToArray();
        }

        private void Forget()
        {
            Drain();
            while (_warnings.TryDequeue(out _)) { }
        }

        private static void Drain()
        {
            Assert.IsTrue(MonitorQueue.WaitForDrain(5000), "Monitor queue did not drain");
            Thread.Sleep(50);
        }

        private void OnMonitorChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MonitorQueue.MonitorEntry)) _warnings.Enqueue(MonitorQueue.MonitorEntry.Message);
        }

        private sealed class BusySimulatorCommand : MountCommandBase
        {
            public BusySimulatorCommand() : base(MountQueue.NewId) { }

            public override void Execute(Actions actions)
            {
                Thread.Sleep(BusyMs);
                Successful = true;
            }
        }

        private sealed class BusySkyCommand : SkyCommandBase
        {
            public BusySkyCommand() : base(SkyQueue.NewId) { }

            public override void Execute(SkyWatcher skyWatcher)
            {
                Thread.Sleep(BusyMs);
                Successful = true;
            }
        }
    }
}
