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
// ReSharper disable RedundantAssignment
using ASCOM.DeviceInterface;
using ASCOM.Utilities;
using GS.Principles;
using GS.Server.Alignment;
using GS.Server.AutoHome;
using GS.Server.Helpers;
using GS.Server.Pec;
using GS.Server.Pulses;
using GS.Server.Windows;
using GS.Shared;
using GS.Simulator;
using GS.SkyWatcher;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using static System.Math;
using AxisStatus = GS.Simulator.AxisStatus;
using Range = GS.Principles.Range;


namespace GS.Server.SkyTelescope
{
    public static class SkyServer
    {
        #region Events

        public static event PropertyChangedEventHandler StaticPropertyChanged;

        #endregion

        #region Fields

        private const double SiderealRate = 15.0410671786691;

        private static readonly Util Util = new Util();
        private static readonly object TimerLock = new object();
        private static readonly object PowerTransitionLock = new object();
        private static readonly object ResumeRecoveryLock = new object();
        private static readonly object AbortSlewLock = new object();
        private static readonly object GoToCancellationLock = new object();
        private static volatile bool _abortSlewInProgress;
        private static MediaTimer _mediaTimer;
        private static MediaTimer _altAzTrackingTimer;
        private static Int32 _altAzTrackingLock;

        // Slew and HC speeds
        private static double _slewSpeedOne;
        private static double _slewSpeedTwo;
        private static double _slewSpeedThree;
        private static double _slewSpeedFour;
        private static double _slewSpeedFive;
        private static double _slewSpeedSix;
        private static double _slewSpeedSeven;
        public static double SlewSpeedEight;

        // HC Anti-Backlash
        private static HcPrevMove _hcPrevMoveRa;
        private static HcPrevMove _hcPrevMoveDec;
        private static readonly IList<double> HcPrevMovesDec = new List<double>();

        private static Vector _homeAxes;
        private static volatile bool _homeAxesValid;
        // App axes derived from mount axes by AxesMountToApp
        private static Vector _appAxes;
        //private static Vector _targetAxes;
        private static Vector _altAzSync;
        public static readonly List<SpiralPoint> SpiralCollection;

        // AlignmentModel
        public static readonly AlignmentModel AlignmentModel;

        // Cancellation token sources for go to and pulse guide async operations
        private static volatile CancellationTokenSource _ctsGoTo;
        private static volatile CancellationTokenSource _ctsPulseGuideRa;
        private static volatile CancellationTokenSource _ctsPulseGuideDec;
        private static volatile CancellationTokenSource _ctsHcPulseGuide;
        #endregion Fields 

        static SkyServer()
        {
            try
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = "Loading SkyServer"
                };
                MonitorLog.LogToMonitor(monitorItem);

                // load default or user property settings
                SkySettings.Load();

                // load some things
                Defaults();

                SpiralCollection = new List<SpiralPoint>();

                // set local to NaN for constructor
                _appAxes = new Vector(double.NaN, double.NaN);

                // initialise the alignment model
                AlignmentSettings.Load();
                AlignmentModel = new AlignmentModel(
                    SkySettings.Latitude,
                    SkySettings.Longitude,
                    SkySettings.Elevation)
                {
                    IsAlignmentOn = AlignmentSettings.IsAlignmentOn,
                    ThreePointAlgorithm = ThreePointAlgorithmEnum.BestCentre
                };
                AlignmentModel.Notification += AlignmentModel_Notification;

                // attach handler to watch for SkySettings changing.
                SkySettings.StaticPropertyChanged += PropertyChangedSkySettings;

                // attach handler to watch for AlignmentSettings changing;
                AlignmentSettings.StaticPropertyChanged += PropertyChangedAlignmentSettings;

                // attach handler to watch for pulses changing;
                SkyQueue.StaticPropertyChanged += PropertyChangedSkyQueue;

                // attach handler to watch for pulses changing;
                MountQueue.StaticPropertyChanged += PropertyChangedMountQueue;

                // attach handler to watch for USB removal of the mount serial port
                SkyQueue.SerialDisconnected += SerialDisconnectedEventHandler;

                // attach handler to watch for serial transport failures
                SkyQueue.SerialIoError += SerialIoErrorEventHandler;

            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Error,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{ex.Message}|{ex.StackTrace}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                AlertState = true;
                throw;
            }
        }

        #region Property Settings 

        #region Backers
        private static double _actualAxisX;
        private static double _actualAxisY;
        private static bool _alertState;
        private static Vector _altAzm;
        private static int _autoHomeProgressBar;
        private static volatile bool _autoHomeStop;
        private static bool _asComOn;
        private static string[] _axesVersion;
        private static bool _canHomeSensor;
        private static string _capabilities;
        private static double _declinationXForm;
        private static Vector _guideRate;
        private static volatile bool _isAutoHomeRunning;
        private static bool _isHome;
        private static bool _isPulseGuidingDec;
        private static bool _isPulseGuidingRa;
        private static PierSide _isSideOfPier;
        private static bool _isSlewing;
        private static bool _isSop;
        private static bool _isInFlipZone;
        private static Exception _lastAutoHomeError;
        private static double _lha;
        private static bool _limitAlarm;
        private static bool _lowVoltageEventState;
        private static bool _mountRunning;
        private static bool _monitorPulse;
        private static double _appAxisX;
        private static double _appAxisY;
        private static Exception _mountError;
        private static bool _openSetupDialog;
        private static ParkPosition _parkSelected;
        private static bool _canPPec;
        private static bool _canPolarLed;
        private static bool _canAdvancedCmdSupport;
        private static Vector _raDec;
        private static Vector _rateMoveAxes;
        private static bool _moveAxisActive;
        private static Vector _rateRaDec;
        private static PowerTransitionState _powerTransitionState = PowerTransitionState.Running;
        private static DateTime _lastSuspendUtc;
        private static DateTime _lastResumeUtc;
        private static DateTime _recoveryDeadlineUtc;
        private static int _recoveryAttemptCount;
        private static bool _resumeRecoveryInProgress;
        private static bool _serialRecoveryInProgress;
        private static bool _mountStarting;
        private const int UsbRecoveryWindowSeconds = 10;
        private static readonly int[] SerialIoRecoveryDelaysSeconds = { 1, 2, 5 };
        private static bool _resumeErrorSuppressionEligible;
        private static double _rightAscensionXForm;
        private static bool _rotate3DModel;
        private static double _slewSettleTime;
        private static double _siderealTime;
        private static bool _spiralChanged;
        private static Vector _targetRaDec;
        private static TrackingMode _trackingMode;
        private static bool _tracking; //off
        private static bool _snapPort1Result;
        private static bool _snapPort2Result;
        private static double[] _steps;
        private static bool _flipOnNextGoto;
        private static bool _mountPositionUpdated;
        private static readonly object MountPositionUpdatedLock = new object();
        #endregion

        /// <summary>
        /// UI display for actual positions in degrees
        /// </summary>
        public static double ActualAxisX
        {
            get => _actualAxisX;
            private set
            {
                // if (Math.Abs(value - _actualAxisX) < 0.000000000000001) { return; }
                _actualAxisX = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI display for actual positions in degrees
        /// </summary>
        public static double ActualAxisY
        {
            get => _actualAxisY;
            private set
            {
                // if (Math.Abs(value - _actualAxisY) < 0.000000000000001) { return; }
                _actualAxisY = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Alerts to UI
        /// </summary>
        public static bool AlertState
        {
            get => _alertState;
            set
            {
                if (value == AlertState) { return; }
                if (value) { Synthesizer.Speak(Application.Current.Resources["vceError"].ToString()); }
                _alertState = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Positions converted from mount
        /// </summary>
        public static double Altitude
        {
            get => _altAzm.Y;
            private set
            {
                // if (Math.Abs(value - _altAzm.Y) < 0.000000000000001) { return; }
                _altAzm.Y = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Positions converted from mount
        /// </summary>
        public static double Azimuth
        {
            get => _altAzm.X;
            private set
            {
                // if (Math.Abs(value - _altAzm.X) < 0.000000000000001) { return; }
                _altAzm.X = value;
                OnStaticPropertyChanged();
            }
        }


        static void CheckHomeState()
        {
            // Home axis values are mount values internally
            var home = Axes.AxesMountToApp(new[] { HomeAxes.X, HomeAxes.Y });
            var h = new Vector(home[0], home[1]);
            var m = new Vector(_appAxes.X, _appAxes.Y);
            double dX = Abs(m.X - h.X);
            dX = Min(dX, 360.0 - dX);   // Az Alt can have home (0, 0) so wrap at 360
            double dY = Abs(m.Y - h.Y);
            var d = new Vector(dX, dY);
            var r = d.LengthSquared < 0.01414;
            AtHome = r;
        }

        private static bool _atHome;
        /// <summary>
        /// within 0.1 degree circular range to trigger home
        /// </summary>
        public static bool AtHome
        {
            get => _atHome;
            set
            {
                if (_atHome == value) { return; }
                _atHome = value;
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Is at park position
        /// </summary>
        public static bool AtPark
        {
            get => SkySettings.AtPark;
            set
            {
                if (SkySettings.AtPark == value) { return; }
                SkySettings.AtPark = value;
                OnStaticPropertyChanged();
                Synthesizer.Speak(value ? Application.Current.Resources["vceParked"].ToString() : Application.Current.Resources["vceUnParked"].ToString());

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// UI progress bar for autoHome 
        /// </summary>
        public static int AutoHomeProgressBar
        {
            get => _autoHomeProgressBar;
            set
            {
                _autoHomeProgressBar = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Cancel button status for auto home
        /// </summary>
        public static bool AutoHomeStop
        {
            get => _autoHomeStop;
            set
            {
                _autoHomeStop = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Allow asCom driver to process calls
        /// </summary>
        public static bool AsComOn
        {
            get => _asComOn;
            set
            {
                _asComOn = value;

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                OnStaticPropertyChanged();
            }
        }

        
        public static string[] AxesVersion
        {
            get => _axesVersion;
            set
            {
                if (_axesVersion == value) { return; }
                _axesVersion = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Support for a home sensor
        /// </summary>
        public static bool CanHomeSensor
        {
            get => _canHomeSensor;
            private set
            {
                if (_canHomeSensor == value) { return; }
                _canHomeSensor = value;
                OnStaticPropertyChanged();
            }
        }

        public static string Capabilities
        {
            get => _capabilities;
            set
            {
                if (_capabilities == value) { return; }
                _capabilities = value;
                OnStaticPropertyChanged();
            }
        }

        public static double ControllerVoltage
        {
            get
            {
                try
                {
                    var status = new SkyGetControllerVoltage(SkyQueue.NewId, AxisId.Axis1);
                    return SkyQueue.GetCommandResult(status).Result;
                }
                catch (Exception)
                {
                    return double.NaN;
                }
            }
        }

        public static event EventHandler PowerResumeHandled;

        /// <summary>
        /// Positions converted from mount
        /// </summary>
        public static double Declination
        {
            get => _raDec.Y;
            private set
            {
                if (Math.Abs(value - _raDec.Y) < 0.000000000000001) { return; }
                _raDec.Y = value;
            }
        }

        /// <summary>
        /// UI display for converted dec
        /// </summary>
        public static double DeclinationXForm
        {
            get => _declinationXForm;
            private set
            {
                _declinationXForm = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Factor to convert steps, Sky Watcher in rad
        /// </summary>
        private static double[] FactorStep { get; set; }

        /// <summary>
        /// Home axes in mount coordinate space, computed from SkySettings and cached until invalidated.
        /// </summary>
        private static Vector HomeAxes
        {
            get
            {
                if (!_homeAxesValid)
                {
                    _homeAxes = GetHomeAxes(SkySettings.HomeAxisX, SkySettings.HomeAxisY);
                    _homeAxesValid = true;
                }
                return _homeAxes;
            }
        }

        /// <summary>
        /// UI Checkbox option to flip on the next goto
        /// </summary>
        public static bool FlipOnNextGoto
        {
            get => _flipOnNextGoto;
            set
            {
                _flipOnNextGoto = value;

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// The current Declination movement rate offset for telescope guiding (degrees/sec) 
        /// </summary>
        public static double GuideRateDec
        {
            get => _guideRate.Y;
            set => _guideRate.Y = value;
        }

        /// <summary>
        /// The current Right Ascension movement rate offset for telescope guiding (degrees/sec) 
        /// </summary>
        public static double GuideRateRa
        {
            get => _guideRate.X;
            set => _guideRate.X = value;
        }
        /// <summary>
        /// Current Tab being viewed by the user
        /// </summary>
        public static Main.IPageVM SelectedTab { get; set; }

        private static bool _hcPulseDone;
        public static bool HcPulseDone
        {
            get => _hcPulseDone;
            set
            {
                _hcPulseDone = value;
                OnStaticPropertyChanged();
            }
        }
        
        /// <summary>
        /// Checks if the auto home async process is running
        /// </summary>
        public static bool IsAutoHomeRunning
        {
            get => _isAutoHomeRunning;
            private set
            {
                _isAutoHomeRunning = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI indicator for at home
        /// </summary>
        public static bool IsHome
        {
            get => _isHome;
            private set
            {
                if (value == _isHome) { return; }
                _isHome = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI indicator
        /// </summary>
        public static PierSide IsSideOfPier
        {
            get => _isSideOfPier;
            private set
            {
                if (value == IsSideOfPier) return;
                string sideOfPierVoice = string.Empty;
                switch (SkySettings.AlignmentMode)
                {
                    case AlignmentModes.algAltAz:
                        sideOfPierVoice = Application.Current.Resources["vceSop" + ((PierSideUI)value + 4).ToString()].ToString();
                        break;
                    case AlignmentModes.algPolar:
                        sideOfPierVoice = Application.Current.Resources["vceSop" + ((PierSideUI)value + 2).ToString()].ToString();
                        break;
                    case AlignmentModes.algGermanPolar:
                        sideOfPierVoice = Application.Current.Resources["vceSop" + ((PierSideUI)value + 0).ToString()].ToString();
                        break;
                }
                Synthesizer.Speak(sideOfPierVoice);
                _isSideOfPier = value;
                OnStaticPropertyChanged();

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}|{_appAxes.Y}|{_appAxes.Y < 90 || _appAxes.Y.IsEqualTo(90, 0.0000000001)}|{_appAxes.Y > -90 || _appAxes.Y.IsEqualTo(-90, 0.0000000001)} "
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// UI indicator for flip zone
        /// </summary>
        public static bool IsInFlipZone
        {
            get => _isInFlipZone;

            private set
            {
                if (_isInFlipZone == value) { return; }
                _isInFlipZone = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// status for goto
        /// </summary>
        public static bool IsSlewing
        {
            get => _isSlewing;
            private set
            {
                if (_isSlewing == value) { return; }
                _isSlewing = value;
                OnStaticPropertyChanged();
            }
        }

        public static bool AbortSlewInProgress => _abortSlewInProgress;

        /// <summary>
        /// Set when a slew fails part way, reported by ASCOM Slewing until another slew is initiated
        /// </summary>
        public static Exception SlewFault { get; private set; }

        /// <summary>
        /// Set when mount IO has failed, held until the mount has been restarted or recovered successfully
        /// </summary>
        private static bool _serialIoFailed;
        public static bool SerialIoFailed
        {
            get => _serialIoFailed;
            private set
            {
                if (_serialIoFailed == value) { return; }
                _serialIoFailed = value;
                OnStaticPropertyChanged();
            }
        }
        
        /// <summary>
        /// status for goto
        /// </summary>
        public static bool IsSop
        {
            get => _isSop;
            private set
            {
                if (_isSop == value) { return; }
                _isSop = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Starts/Stops current selected mount
        /// </summary>
        public static bool IsMountRunning
        {
            get
            {
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        _mountRunning = MountQueue.IsRunning;
                        break;
                    case MountType.SkyWatcher:
                        _mountRunning = SkyQueue.IsRunning;
                        break;
                }

                return _mountRunning;
            }
            set
            {
                _mountRunning = value;
                LoopCounter = 0;
                if (value)
                {
                    _mountStarting = true;
                    try { MountStart(); }
                    finally { _mountStarting = false; }
                }
                else
                {
                    MountStop();
                }

                OnStaticPropertyChanged();
            }
        }

        public static PowerTransitionState CurrentPowerTransitionState
        {
            get
            {
                lock (PowerTransitionLock)
                {
                    return _powerTransitionState;
                }
            }
        }

        public static DateTime LastSuspendUtc
        {
            get
            {
                lock (PowerTransitionLock)
                {
                    return _lastSuspendUtc;
                }
            }
        }

        public static DateTime LastResumeUtc
        {
            get
            {
                lock (PowerTransitionLock)
                {
                    return _lastResumeUtc;
                }
            }
        }

        public static bool ShouldApplySkyWatcherResumeRecovery
        {
            get
            {
                return SkySettings.Mount == MountType.SkyWatcher
                       && SkySystem.ConnType == ConnectType.Com
                       && SkyQueue.IsRunning
                       && IsMountRunning;
            }
        }

        public static bool IsSkyWatcherSerialRecoveryActive
        {
            get
            {
                var state = CurrentPowerTransitionState;
                return state == PowerTransitionState.Suspending
                       || state == PowerTransitionState.Resuming
                       || state == PowerTransitionState.RecoveringIo;
            }
        }

        private static bool ShouldSuppressResumeTransportErrors
        {
            get
            {
                lock (ResumeRecoveryLock)
                {
                    return _resumeErrorSuppressionEligible
                           && SkySettings.Mount == MountType.SkyWatcher
                           && SkySystem.ConnType == ConnectType.Com;
                }
            }
        }

        public static bool IsResumeRecoveryInProgress
        {
            get
            {
                lock (ResumeRecoveryLock)
                {
                    return _resumeRecoveryInProgress;
                }
            }
        }

        public static DateTime RecoveryDeadlineUtc
        {
            get
            {
                lock (ResumeRecoveryLock)
                {
                    return _recoveryDeadlineUtc;
                }
            }
        }

        public static int RecoveryAttemptCount
        {
            get
            {
                lock (ResumeRecoveryLock)
                {
                    return _recoveryAttemptCount;
                }
            }
        }

        public static void NotifyPowerSuspending()
        {
            PowerTransitionState state;
            DateTime suspendUtc;
            bool shouldApplyRecovery;

            lock (PowerTransitionLock)
            {
                _lastSuspendUtc = HiResDateTime.UtcNow;
                _powerTransitionState = PowerTransitionState.Suspending;
                state = _powerTransitionState;
                suspendUtc = _lastSuspendUtc;
                shouldApplyRecovery = ShouldApplySkyWatcherResumeRecovery;
                if (shouldApplyRecovery) { SkyQueue.PowerSuspended = true; }
            }

            var monitorItem = new MonitorEntry
            {
                Datetime = suspendUtc,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"State:{state}|Mount:{SkySettings.Mount}|ConnType:{SkySystem.ConnType}|IsMountRunning:{IsMountRunning}|ApplyRecovery:{shouldApplyRecovery}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            if (shouldApplyRecovery)
            {
                StopPositionUpdateTimer();

                if (_altAzTrackingTimer != null)
                {
                    _altAzTrackingTimer.Tick -= AltAzTrackingTimerEvent;
                    _altAzTrackingTimer.Stop();
                    _altAzTrackingTimer.Dispose();
                    _altAzTrackingTimer = null;
                }

                SendFastSuspendStop(suspendUtc);
            }
        }

        public static void NotifyPowerResumed()
        {
            PowerTransitionState state;
            DateTime resumeUtc;
            bool shouldApplyRecovery;

            lock (PowerTransitionLock)
            {
                _lastResumeUtc = HiResDateTime.UtcNow;
                _powerTransitionState = PowerTransitionState.Resuming;
                state = _powerTransitionState;
                resumeUtc = _lastResumeUtc;
                shouldApplyRecovery = ShouldApplySkyWatcherResumeRecovery;
                SkyQueue.PowerSuspended = false;
            }

            lock (ResumeRecoveryLock)
            {
                _resumeErrorSuppressionEligible = shouldApplyRecovery;
            }

            var monitorItem = new MonitorEntry
            {
                Datetime = resumeUtc,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"State:{state}|Mount:{SkySettings.Mount}|ConnType:{SkySystem.ConnType}|IsMountRunning:{IsMountRunning}|ApplyRecovery:{shouldApplyRecovery}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            if (shouldApplyRecovery)
            {
                StartResumeRecovery();
                return;
            }

            lock (PowerTransitionLock)
            {
                _powerTransitionState = IsMountRunning
                    ? PowerTransitionState.Running
                    : PowerTransitionState.Disconnected;
            }

            if (IsMountRunning) { PowerRequestHelper.Reassert(); }

            RaisePowerResumeHandled();
        }

        private static void SendFastSuspendStop(DateTime suspendUtc)
        {
            try
            {
                string detail;
                var sent = SkyQueue.TrySendSuspendStop(TimeSpan.FromSeconds(1), out detail);
                if (detail == null)
                {
                    detail = "SuspendStopUnavailable";
                }

                var monitorItem = new MonitorEntry
                {
                    Datetime = suspendUtc,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = sent ? MonitorType.Information : MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = detail
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            catch (Exception ex)
            {
                var failureMonitorItem = new MonitorEntry
                {
                    Datetime = suspendUtc,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{ex.Message}|{ex.InnerException?.Message}"
                };
                MonitorLog.LogToMonitor(failureMonitorItem);
            }
        }

        private static void StartResumeRecovery()
        {
            lock (ResumeRecoveryLock)
            {
                if (_resumeRecoveryInProgress)
                {
                    var duplicateMonitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Information,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = "Resume recovery already running"
                    };
                    MonitorLog.LogToMonitor(duplicateMonitorItem);
                    return;
                }

                _resumeRecoveryInProgress = true;
                _recoveryAttemptCount = 0;
                _recoveryDeadlineUtc = HiResDateTime.UtcNow.AddSeconds(30);
            }

            Task.Run(() => ExecuteResumeRecovery());
        }

        private static void ExecuteResumeRecovery()
        {
            try
            {
                var startMonitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Deadline:{RecoveryDeadlineUtc:O}|Mount:{SkySettings.Mount}|ConnType:{SkySystem.ConnType}"
                };
                MonitorLog.LogToMonitor(startMonitorItem);

                Thread.Sleep(TimeSpan.FromSeconds(1));
                if (TryFastResumeValidation())
                {
                    CompleteResumeRecovery(true, "Fast validation succeeded");
                    return;
                }

                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    if (HiResDateTime.UtcNow >= RecoveryDeadlineUtc)
                    {
                        break;
                    }

                    lock (ResumeRecoveryLock)
                    {
                        _recoveryAttemptCount = attempt;
                    }

                    if (TryReconnectAfterResume(attempt))
                    {
                        CompleteResumeRecovery(true, $"Reconnect succeeded attempt {attempt}");
                        return;
                    }
                }

                CompleteResumeRecovery(false, "Resume recovery failed before deadline");
            }
            catch (Exception ex)
            {
                CompleteResumeRecovery(false, ex.Message);
            }
        }

        private static bool TryFastResumeValidation()
        {
            var command = new SkyGetMotorCardVersion(SkyQueue.NewId, AxisId.Axis1);
            const int fastValidationTimeoutMs = 1500;
            var completed = false;

            try
            {
                completed = command.CompletionEvent.Wait(fastValidationTimeoutMs);
            }
            catch (Exception ex)
            {
                command.Exception = ex;
                command.Successful = false;
            }

            if (!completed && command.Exception == null)
            {
                command.Exception = new TimeoutException($"Fast validation timed out after {fastValidationTimeoutMs}ms");
                command.Successful = false;
            }

            var success = completed && command.Successful && command.Exception == null && command.Result != null;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = success ? MonitorType.Information : MonitorType.Warning,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = success
                    ? $"MotorCard:{command.Result}|TimeoutMs:{fastValidationTimeoutMs}"
                    : $"{command.Exception?.Message ?? "Fast validation failed"}|TimeoutMs:{fastValidationTimeoutMs}|Completed:{completed}|Successful:{command.Successful}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            return success;
        }

        private static bool TryReconnectAfterResume(int attempt)
        {
            lock (PowerTransitionLock)
            {
                _powerTransitionState = PowerTransitionState.RecoveringIo;
            }

            var reconnectMonitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Attempt:{attempt}|Deadline:{RecoveryDeadlineUtc:O}"
            };
            MonitorLog.LogToMonitor(reconnectMonitorItem);

            if (IsSlewing) { SlewFault = new Exception("Slew interrupted by serial recovery"); }
            Tracking = false;
            CancelAllAsync();
            StopPositionUpdateTimer();
            if (_altAzTrackingTimer != null) { _altAzTrackingTimer.Tick -= AltAzTrackingTimerEvent; }
            _altAzTrackingTimer?.Stop();
            SkyQueue.Stop();
            SkySystem.ConnectSerial = false;

            Thread.Sleep(TimeSpan.FromSeconds(attempt == 1 ? 1 : attempt == 2 ? 3 : 5));
            SkySystem.DiscoverSerialDevices();
            SkySystem.ConnectSerial = true;
            if (!SkySystem.ConnectSerial)
            {
                return false;
            }

            if (!StartSkyWatcherQueue())
            {
                return false;
            }

            if (!TryFastResumeValidation())
            {
                return false;
            }

            InitializeSkyWatcherController();

            _altAzTrackingTimer = new MediaTimer { Period = SkySettings.AltAzTrackingUpdateInterval, Resolution = 5 };
            _altAzTrackingTimer.Tick += AltAzTrackingTimerEvent;
            return true;
        }

        private static bool StartSkyWatcherQueue()
        {
            var skyWatcherStartup = BuildSkyWatcherStartupOptions();
            SkyQueue.Start(SkySystem.Serial, skyWatcherStartup.Custom360Steps, skyWatcherStartup.CustomWormSteps, LowVoltageEventSet);
            return SkyQueue.IsRunning;
        }

        // Controller caches are recreated with the queue; settings remain in memory across hibernate.
        // Keep position resets and alignment setup in MountConnect, not in this shared sequence.
        private static void InitializeSkyWatcherController()
        {
            SkyTasks(MountTaskName.AllowAdvancedCommandSet);
            SkyTasks(MountTaskName.LoadDefaults);
            SkyTasks(MountTaskName.GetAxisVersions);
            SkyTasks(MountTaskName.StepsPerRevolution);
            SkyTasks(MountTaskName.StepsWormPerRevolution);
            SkyTasks(MountTaskName.StopAxes);
            SkyTasks(MountTaskName.Encoders);
            SkyTasks(MountTaskName.FullCurrent);
            SkyTasks(MountTaskName.SetSt4Guiderate);
            SkyTasks(MountTaskName.SetSouthernHemisphere);
            SkyTasks(MountTaskName.MountName);
            SkyTasks(MountTaskName.MountVersion);
            SkyTasks(MountTaskName.StepTimeFreq);
            SkyTasks(MountTaskName.CanPpec);
            SkyTasks(MountTaskName.CanPolarLed);
            SkyTasks(MountTaskName.PolarLedLevel);
            SkyTasks(MountTaskName.CanHomeSensor);
            SkyTasks(MountTaskName.DecPulseToGoTo);
            SkyTasks(MountTaskName.AlternatingPpec);
            SkyTasks(MountTaskName.MinPulseDec);
            SkyTasks(MountTaskName.MinPulseRa);
            SkyTasks(MountTaskName.MonitorPulse);
            SkyTasks(MountTaskName.GetFactorStep);
            SkyTasks(MountTaskName.Capabilities);
            SkyTasks(MountTaskName.CanAdvancedCmdSupport);
            if (CanPPec) SkyTasks(MountTaskName.Pec);

            var raWormTeeth = (int)(StepsPerRevolution[0] / StepsWormPerRevolution[0]);
            var decWormTeeth = (int)(StepsPerRevolution[1] / StepsWormPerRevolution[1]);
            WormTeethCount = new[] { raWormTeeth, decWormTeeth };
            PecBinSteps = StepsPerRevolution[0] / (WormTeethCount[0] * 1.0) / PecBinCount;
            CalcCustomTrackingOffset();
        }

        private static SkyWatcherStartupOptions BuildSkyWatcherStartupOptions()
        {
            var custom360Steps = new[] { 0, 0 };
            var customWormSteps = new[] { 0.0, 0.0 };
            if (SkySettings.CustomGearing)
            {
                custom360Steps = new[] { SkySettings.CustomRa360Steps, SkySettings.CustomDec360Steps };
                customWormSteps = new[]
                {
                    (double)SkySettings.CustomRa360Steps / SkySettings.CustomRaWormTeeth,
                    (double)SkySettings.CustomDec360Steps / SkySettings.CustomDecWormTeeth
                };
            }

            return new SkyWatcherStartupOptions(custom360Steps, customWormSteps);
        }

        private static void CompleteResumeRecovery(bool succeeded, string detail)
        {
            lock (ResumeRecoveryLock)
            {
                _resumeErrorSuppressionEligible = false;
            }

            if (succeeded)
            {
                // Both fast validation and reconnect must restore position polling before recovery completes.
                StartPositionUpdateTimer();
                lock (TimerLock)
                {
                    detail += $"|UpdateTimerID:{_mediaTimer?.TimerID}|UpdateTimerRunning:{_mediaTimer?.IsRunning}";
                }
            }

            lock (ResumeRecoveryLock)
            {
                _resumeRecoveryInProgress = false;
                _recoveryDeadlineUtc = default(DateTime);
            }

            // Update the flag before the power state so the gate never sees a gap
            SerialIoFailed = !succeeded;

            lock (PowerTransitionLock)
            {
                _powerTransitionState = succeeded ? PowerTransitionState.Running : PowerTransitionState.Disconnected;
            }

            if (succeeded)
            {
                PowerRequestHelper.Reassert();
            }
            else
            {
                IsMountRunning = false;
            }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = succeeded ? MonitorType.Information : MonitorType.Warning,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Succeeded:{succeeded}|Attempts:{RecoveryAttemptCount}|{detail}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            RaisePowerResumeHandled();
        }

        private static void RaisePowerResumeHandled()
        {
            var handler = PowerResumeHandled;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(null, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"PowerResumeHandledSubscriberFailed|{ex.Message}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Pulse reporting to driver
        /// Alt Az uses both axes so always synchronous pulse guiding on one of Ra or Dec
        /// </summary>
        public static bool IsPulseGuiding => (IsPulseGuidingDec || IsPulseGuidingRa); 

        /// <summary>
        /// Checks if the auto home async process is running
        /// </summary>
        public static Exception LastAutoHomeError
        {
            get => _lastAutoHomeError;
            private set
            {
                _lastAutoHomeError = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// applies backlash to pulse
        /// </summary>
        private static GuideDirections LastDecDirection { get; set; }

        /// <summary>
        /// Local Hour Angle
        /// </summary>
        public static double Lha
        {
            get => _lha;
            private set
            {
                if (Math.Abs(value - _lha) < 0.000000000000001) { return; }
                _lha = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI indicator for axes limits
        /// </summary>
        public static bool LimitAlarm
        {
            get => _limitAlarm;
            private set
            {
                if (LimitAlarm == value) return;
                _limitAlarm = value;
                if (value) Synthesizer.Speak(Application.Current.Resources["vceLimit"].ToString());
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}|{ActualAxisX}|{ActualAxisY}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// 
        /// </summary>
        public struct LimitStatusType
        {
            public bool AtLowerLimitAxisX { get; set; }
            public bool AtUpperLimitAxisX { get; set; }
            public bool AtLowerLimitAxisY { get; set; }
            public bool AtUpperLimitAxisY { get; set; }
            public bool AtLimit => AtLowerLimitAxisX || AtUpperLimitAxisX || AtLowerLimitAxisY || AtUpperLimitAxisY;
        }

        public static LimitStatusType LimitStatus;

        /// <summary>
        /// Count number of times server loop is executed
        /// </summary>
        public static ulong LoopCounter { get; private set; }

        /// <summary>
        /// use monitoring for charts
        /// </summary>
        public static bool MonitorPulse
        {
            private get => _monitorPulse;
            set
            {
                if (_monitorPulse == value) return;
                _monitorPulse = value;

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                SimTasks(MountTaskName.MonitorPulse);
                SkyTasks(MountTaskName.MonitorPulse);
            }
        }

        /// <summary>
        /// Low voltage event from mount status
        /// </summary>
        public static bool LowVoltageEventState
        {
            get => _lowVoltageEventState;
            private set
            {
                _lowVoltageEventState = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI diagnostics option
        /// </summary>
        public static double AppAxisX
        {
            get => _appAxisX;
            private set
            {
                if (Math.Abs(value - _appAxisX) < 0.000000000000001) return;
                _appAxisX = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// UI diagnostics option
        /// </summary>
        public static double AppAxisY
        {
            get => _appAxisY;
            private set
            {
                if (Math.Abs(value - _appAxisY) < 0.000000000000001) return;
                _appAxisY = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Mount name
        /// </summary>
        public static string MountName { get; private set; }

        /// <summary>
        /// Controller board version
        /// </summary>
        public static string MountVersion { get; private set; }

        /// <summary>
        /// Used to inform and show error on the UI thread
        /// </summary>
        public static Exception MountError
        {
            get => _mountError;
            private set
            {
                _mountError = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Status of primary axis move
        /// </summary>
        public static bool MovePrimaryAxisActive => _rateMoveAxes.X != 0.0;

        /// <summary>
        /// Status of secondary axis move
        /// </summary>
        public static bool MoveSecondaryAxisActive => _rateMoveAxes.Y != 0.0;

        public static bool MoveAxisActive
        {
            get => _moveAxisActive;
            set
            {
                _moveAxisActive = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Persistence of the rtf document while switching tabs
        /// </summary>
        public static string Notes { get; set; }

        /// <summary>
        /// Opens and tracks settings screen
        /// </summary>
        public static bool OpenSetupDialog
        {
            get => _openSetupDialog;
            set
            {
                _openSetupDialog = value;
                OpenSetupDialogFinished = !value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Ensures settings only open once
        /// </summary>
        public static bool OpenSetupDialogFinished { get; set; }

        /// <summary>
        /// Park position selected set from UI or AsCom
        /// </summary>
        public static ParkPosition ParkSelected
        {
            get => _parkSelected;
            set
            {
                if (value == null)
                {
                    _parkSelected = null;
                    OnStaticPropertyChanged();
                    return;
                }

                if (_parkSelected != null)
                {
                    if (_parkSelected.Name == value.Name && 
                        Math.Abs(_parkSelected.X - value.X) <= 0.001 &&
                        Math.Abs(_parkSelected.Y - value.Y) <= 0.001)
                    {
                        return;
                    }
                }

                _parkSelected = value;

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value.Name}|{value.X}|{value.Y}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Is Dec pulse guiding
        /// </summary>
        public static bool IsPulseGuidingDec
        {
            get => _isPulseGuidingDec;
            set
            {
                if (_isPulseGuidingDec != value)
                {
                    _isPulseGuidingDec = value;
                    // reset Dec pulse guiding cancellation token source
                    if (!_isPulseGuidingDec && _ctsPulseGuideDec != null)
                    {
                        _ctsPulseGuideDec?.Dispose();
                        _ctsPulseGuideDec = null;
                    }
                }
            }
        }

        /// <summary>
        /// Is Ra pulse guiding
        /// </summary>
        public static bool IsPulseGuidingRa
        {
            get => _isPulseGuidingRa;
            set
            {
                if (_isPulseGuidingRa != value)
                {
                    _isPulseGuidingRa = value;
                    // reset Ra pulse guiding cancellation token source
                    if (!_isPulseGuidingRa && _ctsPulseGuideRa != null)
                    {
                        _ctsPulseGuideRa?.Dispose();
                        _ctsPulseGuideRa = null;
                    }
                }
            }
        }

        /// <summary>
        /// Positions converted from mount
        /// </summary>
        public static double RightAscension
        {
            get => _raDec.X;
            private set
            {
                if (Math.Abs(value - _raDec.X) < 0.000000000000001) return;
                _raDec.X = value;
            }
        }

        /// <summary>
        /// Move Secondary axis at the given rate in degrees, MoveAxis
        /// Tracking if enabled:
        /// - is restored for the Secondary axis when MoveAxis is called with rate = 0
        /// - continues for the Primary axis unless it is also executing a MoveAxis command
        /// </summary>
        public static double RateMoveSecondaryAxis
        {
            private get => _rateMoveAxes.Y;
            set
            {
                if (Math.Abs(_rateMoveAxes.Y - value) < .0000000001) return;
                _rateMoveAxes.Y = value;
                CancelAllAsync();
                // Set slewing state
                SetRateMoveSlewState();
                // Move axis at requested rate
                Action waitForCommand;
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        var simCmd = new CmdMoveAxisRate(0, Axis.Axis2, -_rateMoveAxes.Y);
                        waitForCommand = () => MountQueue.GetCommandResult(simCmd);
                        break;
                    case MountType.SkyWatcher:
                        var skyCmd = new SkyAxisSlew(0, AxisId.Axis2, _rateMoveAxes.Y);
                        waitForCommand = () => SkyQueue.GetCommandResult(skyCmd);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
                // Stopping: wait for the axis to decelerate to a full stop before tracking is restored
                if (_rateMoveAxes.Y == 0.0) WaitRateAxisStopped(waitForCommand, AxisId.Axis2);
                // Update tracking if required
                if (Tracking) SetTracking();
                // Slewing stays true until the axis has actually stopped
                CompleteRateMoveStop(waitForCommand);

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{_rateMoveAxes.Y}|{SkyTrackingOffset[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Move Primary axis at the given rate in degrees, MoveAxis
        /// Tracking if enabled:
        /// - is restored for the Primary axis when MoveAxis is called with rate = 0
        /// - continues for the Secondary axis unless it is also executing a MoveAxis command
        /// </summary>
        public static double RateMovePrimaryAxis
        {
            private get => _rateMoveAxes.X;
            set
            {
                if (Math.Abs(_rateMoveAxes.X - value) < 0.0000000001) return;
                _rateMoveAxes.X = value;
                CancelAllAsync();
                // Set slewing state
                SetRateMoveSlewState();
                // Move axis at requested rate
                Action waitForCommand;
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        var simCmd = new CmdMoveAxisRate(0, Axis.Axis1, _rateMoveAxes.X);
                        waitForCommand = () => MountQueue.GetCommandResult(simCmd);
                        break;
                    case MountType.SkyWatcher:
                        var skyCmd = new SkyAxisSlew(0, AxisId.Axis1, _rateMoveAxes.X);
                        waitForCommand = () => SkyQueue.GetCommandResult(skyCmd);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
                // Stopping: wait for the axis to decelerate to a full stop before tracking is restored
                if (_rateMoveAxes.X == 0.0) WaitRateAxisStopped(waitForCommand, AxisId.Axis1);
                // Update tracking if required
                if (Tracking) SetTracking();
                // Slewing stays true until the axis has actually stopped
                CompleteRateMoveStop(waitForCommand);
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{_rateMoveAxes.X}|{SkyTrackingOffset[0]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Set/ reset tracking and slewing state whilst MoveAxis is active
        /// </summary>
        /// <param name="stopConfirmed">true once the axes have actually stopped. Until then, with no MoveAxis
        /// active, the slewing state is left as is so Slewing stays true while the axes decelerate</param>
        private static void SetRateMoveSlewState(bool stopConfirmed = false)
        {
            if (MovePrimaryAxisActive || MoveSecondaryAxisActive)
            {
                SlewFault = null;
                MoveAxisActive = true;
                IsSlewing = true;
                SlewState = SlewType.SlewMoveAxis;
            }
            if (!MovePrimaryAxisActive && !MoveSecondaryAxisActive)
            {
                if (!stopConfirmed && IsMountRunning && MoveAxisActive) { return; }
                MoveAxisActive = false;
                IsSlewing = false;
                SlewState = SlewType.SlewNone;
                if (Tracking) SkyPredictor.Set(RightAscensionXForm, DeclinationXForm);
            }
        }

        /// <summary>
        /// After a MoveAxis rate has been set to 0, waits for the rate command to run and, on a SkyWatcher mount,
        /// for the axis to report full stop (deceleration finished). Gives up after 5 s.
        /// The simulator stops as soon as the command has run.
        /// </summary>
        private static void WaitRateAxisStopped(Action waitForCommand, AxisId axis)
        {
            if (!IsMountRunning) { return; }
            waitForCommand?.Invoke();
            if (SkySettings.Mount != MountType.SkyWatcher) { return; }

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 5000 && IsMountRunning)
            {
                var status = new SkyIsAxisFullStop(SkyQueue.NewId, axis);
                if (Convert.ToBoolean(SkyQueue.GetCommandResult(status).Result)) { return; }
                Thread.Sleep(25);
            }
        }

        /// <summary>
        /// After a MoveAxis rate has been set to 0, waits for the stop command to run on the mount and for
        /// the position to refresh, then clears the MoveAxis slewing state. Does nothing if an axis is still moving.
        /// </summary>
        /// <param name="waitForCommand">blocks until the mount has executed the rate command</param>
        private static void CompleteRateMoveStop(Action waitForCommand)
        {
            if (MovePrimaryAxisActive || MoveSecondaryAxisActive) { return; }

            if (IsMountRunning)
            {
                waitForCommand?.Invoke();

                // let the axis finish decelerating, then refresh the position
                var stopwatch = Stopwatch.StartNew();
                MountPositionUpdated = false;
                UpdateSteps();
                while (!MountPositionUpdated && stopwatch.ElapsedMilliseconds < 1000) Thread.Sleep(10);
            }

            // another MoveAxis may have started while waiting
            if (MovePrimaryAxisActive || MoveSecondaryAxisActive) { return; }
            SetRateMoveSlewState(true);
        }

        /// <summary>
        /// The declination tracking rate in degrees, DeclinationRate
        /// corrected direction applied
        /// </summary>
        public static double RateDec
        {
            get => _rateRaDec.Y;
            set
            {
                _rateRaDec.Y = value;
                ActionRateRaDec(false, true); // Update the mount tracking rate

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Data,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{_rateRaDec.Y}|{SkyTrackingOffset[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Store the original DeclinationRate to maintain direction
        /// </summary>
        public static double RateDecOrg { get; set; }

        /// <summary>
        /// The right ascension tracking in degrees, RightAscensionRate
        /// corrected direction applied
        /// </summary>
        public static double RateRa
        {
            get => _rateRaDec.X;
            set
            {
                _rateRaDec.X = value;
                ActionRateRaDec(true, false); // Update the mount tracking rate

                var monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Data,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"{_rateRaDec.X}|{SkyTrackingOffset[0]}"
                    };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Store the original RightAscensionRate and maintain direction
        /// Previous conversions were not exact
        /// </summary>
        public static double RateRaOrg { get; set; }

        /// <summary>
        /// Action Ra and Dec tracking rate offsets
        /// </summary>
        /// <param name="raChanged">The RA offset changed</param>
        /// <param name="decChanged">The Dec offset changed</param>
        private static void ActionRateRaDec(bool raChanged = true, bool decChanged = true)
        {
            // If tracking is on then change the mount tracking rate
            if (Tracking)
            {
                if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                {
                    // get tracking target at time now
                    var raDec = SkyPredictor.GetRaDecAtTime(HiResDateTime.UtcNow);
                    // set predictor parameters ready for tracking
                    SkyPredictor.Set(raDec[0], raDec[1], _rateRaDec.X, _rateRaDec.Y);
                }
                // Only polar mounts map each offset to a single axis; alt-az needs both
                var polar = SkySettings.AlignmentMode != AlignmentModes.algAltAz;
                // wait so the offset is active when the property setter returns
                SetTracking(true, !polar || raChanged, !polar || decChanged);
            }
            else
            {
                if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                {
                    // no tracking target so set to current position 
                    SkyPredictor.Set(RightAscensionXForm, DeclinationXForm, _rateRaDec.X, _rateRaDec.Y);
                }
            }
        }

        /// <summary>
        /// UI display for converted ra
        /// </summary>
        public static double RightAscensionXForm
        {
            get => _rightAscensionXForm;
            private set
            {
                _rightAscensionXForm = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Trigger to rotate the 3D model
        /// </summary>
        public static bool Rotate3DModel
        {
            get => _rotate3DModel;
            set
            {
                _rotate3DModel = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// time in seconds for mount to settle after slew
        /// </summary>
        public static double SlewSettleTime
        {
            get => _slewSettleTime;
            set
            {
                if (Math.Abs(_slewSettleTime - value) <= 0) return;
                _slewSettleTime = value;
            }
        }

        /// <summary>
        /// Moves mount to other side / through the pole
        /// If tracking RA and Dec are unchanged otherwise Alt Az
        /// </summary>
        public static PierSide SideOfPier
        {
            get
            {
                PierSide sideOfPier = PierSide.pierUnknown;
                switch (SkySettings.AlignmentMode)
                {
                    case AlignmentModes.algAltAz:
                        sideOfPier = _actualAxisX >= 0.0 ? PierSide.pierEast : PierSide.pierWest;
                        break;
                    case AlignmentModes.algPolar:
                        sideOfPier = (_appAxes.Y < 90.0000000001 && _appAxes.Y > -90.0000000001) ? PierSide.pierEast : PierSide.pierWest;
                        break;
                    case AlignmentModes.algGermanPolar:
                        if (SouthernHemisphere)
                        {
                            //return _appAxes.Y <= 90 && _appAxes.Y >= -90 ? PierSide.pierWest : PierSide.pierEast;
                            // replaced with ...
                            sideOfPier = (_appAxes.Y < 90.0000000001 && _appAxes.Y > -90.0000000001) ? PierSide.pierWest :PierSide.pierEast;
                        }
                        else
                        {
                            // return _appAxes.Y <= 90 && _appAxes.Y >= -90 ? PierSide.pierEast : PierSide.pierWest;
                            // replaced with ...
                            sideOfPier = (_appAxes.Y < 90.0000000001 && _appAxes.Y > -90.0000000001) ? PierSide.pierEast : PierSide.pierWest;
                        }
                        break;
                }
                return sideOfPier;
            }
            set
            {
                var axes = new[] { ActualAxisX, ActualAxisY };
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}|{SkySettings.HourAngleLimit}|{axes[0]}|{axes[1]}"
                };
                if (IsWithinFlipLimits(Axes.AxesMountToApp(axes)))
                {
                    IsSop = true;
                    if (Tracking)
                    {
                        FlipOnNextGoto = true;
                        SlewRaDec(RightAscension, Declination, true);
                    }
                    else
                    {
                        FlipOnNextGoto = true;
                        SlewAltAz(Altitude, Azimuth);
                    }
                    MonitorLog.LogToMonitor(monitorItem);
                }
                else
                {
                    monitorItem.Type = MonitorType.Warning;
                    MonitorLog.LogToMonitor(monitorItem);
                    throw new InvalidOperationException(
                        $"SideOfPier ({value}) is outside the range of set Limits");

                }
            }
        }

        /// <summary>
        /// Local time
        /// </summary>
        public static double SiderealTime
        {
            get => _siderealTime;
            private set
            {
                _siderealTime = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Total steps per 360
        /// </summary>
        public static long[] StepsPerRevolution { get; private set; }

        /// <summary>
        /// :b Timer Freq
        /// </summary>
        public static long[] StepsTimeFreq { get; private set; }

        /// <summary>
        /// Updates axis upper and lower limit states using raw position in degrees
        /// X and Y axis limit values from SkySettings
        /// </summary>
        /// <param name="rawPositions">Raw position (X,Y) in degrees</param>
        public static void UpdateMountLimitStatus(double[] rawPositions)
        {
            const double oneArcSec = 1.0 / 3600;
            LimitStatus.AtLowerLimitAxisX = rawPositions[0] <= -SkySettings.AxisLimitX - oneArcSec;
            LimitStatus.AtUpperLimitAxisX = rawPositions[0] >= SkySettings.AxisLimitX + oneArcSec;
            var axisUpperLimitY = SkySettings.AxisUpperLimitY;
            var axisLowerLimitY = SkySettings.AxisLowerLimitY;
            if (SkySettings.AlignmentMode == AlignmentModes.algPolar && PolarMode == PolarMode.Left)
            {
                axisLowerLimitY = 180 - SkySettings.AxisUpperLimitY;
                axisUpperLimitY = 180 - SkySettings.AxisLowerLimitY;
            }
            LimitStatus.AtLowerLimitAxisY = rawPositions[1] <= axisLowerLimitY - oneArcSec;
            LimitStatus.AtUpperLimitAxisY = rawPositions[1] >= axisUpperLimitY + oneArcSec;
        }

        /// <summary>
        /// current micro steps, used to update SkyServer and UI
        /// </summary>
        public static double[] Steps => _steps;

        /// <summary>
        /// Applies a position read from the mount
        /// </summary>
        /// <param name="steps">Axis positions</param>
        /// <param name="sampleTimeUtc">When the axes were at those positions. RA depends on the sidereal
        /// time at that moment, not at the time the position is processed</param>
        public static void SetSteps(double[] steps, DateTime sampleTimeUtc)
        {
            _steps = steps;
            var lst = GetLocalSiderealTime(sampleTimeUtc);

            //Implement Pec
            PecCheck();

            double[] axes;
            Interlocked.Increment(ref _positionSequence); // odd while the values used by the limit checks change
            try
            {
                //Convert Positions to degrees
                var rawPositions = new[] { ConvertStepsToDegrees(_steps[0], 0), ConvertStepsToDegrees(_steps[1], 1) };
                UpdateMountLimitStatus(rawPositions);

                // Convert to axis position from physical position
                rawPositions = GetUnsyncedAxes(rawPositions);


                // UI diagnostics in degrees
                ActualAxisX = rawPositions[0];
                ActualAxisY = rawPositions[1];

                // convert positions to local app axes
                axes = Axes.AxesMountToApp(rawPositions);

                // store local app axes to track positions
                _appAxes.X = axes[0];
                _appAxes.Y = axes[1];

                // UI diagnostics for local app exes
                AppAxisX = axes[0];
                AppAxisY = axes[1];

                // Calculate mount Alt/Az
                var altAz = Axes.AxesXyToAzAlt(axes);
                Azimuth = altAz[0];
                Altitude = altAz[1];
            }
            finally
            {
                Interlocked.Increment(ref _positionSequence);
            }

            // Calculate top-o-centric Ra/Dec
            var raDec = Axes.AxesXyToRaDec(axes, lst);
            RightAscension = raDec[0];
            Declination = raDec[1];

            // Calculate EquatorialSystem Property Ra/Dec for UI
            var xy = Transforms.InternalToCoordType(raDec[0], raDec[1]);
            RightAscensionXForm = xy.X;
            DeclinationXForm = xy.Y;

            // LHA is only valid once RA has come from real mount steps
            Lha = Coordinate.Ra2Ha12(RightAscensionXForm, lst);

            OnStaticPropertyChanged(nameof(Steps));
        }

        /// <summary>
        /// Total worm teeth
        /// </summary>
        public static int[] WormTeethCount { get; private set; }

        /// <summary>
        /// Total worm step per 360
        /// </summary>
        public static double[] StepsWormPerRevolution { get; private set; }

        /// <summary>
        /// Set for all types of go tos
        /// </summary>
        public static SlewType SlewState { get; private set; }

        /// <summary>
        /// Camera Port
        /// </summary>
        public static bool SnapPort1 { get; set; }

        public static bool SnapPort2 { get; set; }

        public static bool SnapPort1Result
        {
            get => _snapPort1Result;
            set
            {
                if (_snapPort1Result == value) { return; }
                _snapPort1Result = value;
                OnStaticPropertyChanged();
            }
        }

        public static bool SnapPort2Result
        {
            get => _snapPort2Result;
            set
            {
                if (_snapPort2Result == value) { return; }
                _snapPort2Result = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Southern alignment status
        /// </summary>
        public static bool SouthernHemisphere => SkySettings.Latitude < 0;

        /// <summary>
        /// Used to notify spiral search list was modified
        /// </summary>
        public static bool SpiralChanged
        {
            get => _spiralChanged;
            set
            {
                _spiralChanged = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// used by command-line argument /autoconnect to connect to the mount when the server starts
        /// </summary>
        public static bool StartConnected { get; set; }

        /// <summary>
        /// Dec target for slewing, epoch is same as EquatorialSystem Property
        /// convert to top-o-centric for any internal calculations
        /// </summary>
        public static double TargetDec
        {
            get => _targetRaDec.Y;
            set => _targetRaDec.Y = value;
        }

        /// <summary>
        /// Ra target for slewing, epoch is same as EquatorialSystem Property
        /// convert to top-o-centric for any internal calculations
        /// </summary>
        public static double TargetRa
        {
            get => _targetRaDec.X;
            set => _targetRaDec.X = value;
        }

        /// <summary>
        /// Counts any overlapping events with updating UI that might occur
        /// should always be 0 or event interval is too fast
        /// </summary>
        private static int TimerOverruns { get; set; }

        /// <summary>
        /// Turn off voice for tracking
        /// </summary>
        public static bool TrackingSpeak { private get; set; }

        /// <summary>
        /// Tracking status
        /// AltAzPredictor set / reset for Tracking true / false
        /// </summary>
        public static bool Tracking
        {
            get => _trackingMode != TrackingMode.Off;
            set
            {
                if (value == _tracking)
                {
                    OnStaticPropertyChanged();
                    return;
                } //off

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                SkyPredictor.Reset();
                if (value)
                {
                    // Tracking on
                    if (AtPark)
                    {
                        if (TrackingSpeak) { Synthesizer.Speak(Application.Current.Resources["vceParked"].ToString()); }
                        throw new ASCOM.ParkedException(Application.Current.Resources["exParked"].ToString());
                    }
                    // Set tracking mode based on AlignmentMode and hemisphere
                    SetTrackingMode();
                    switch (SkySettings.AlignmentMode)
                    {
                        case AlignmentModes.algAltAz:
                            AltAzTrackingMode = AltAzTrackingType.Predictor;
                            // Must have a tracking target for Alt Az otherwise just set the reference time to now
                            if (!SkyPredictor.RaDecSet)
                            {
                                SkyPredictor.Set(RightAscensionXForm, DeclinationXForm, 0, 0);
                            }
                            else
                            {
                                SkyPredictor.ReferenceTime = DateTime.Now;
                            }
                            if (TrackingSpeak) Synthesizer.Speak(Application.Current.Resources["vceTrackingOn"].ToString());
                            break;
                        case AlignmentModes.algGermanPolar:
                        case AlignmentModes.algPolar:
                            if (TrackingSpeak) Synthesizer.Speak(Application.Current.Resources["vceTrackingOn"].ToString());
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }
                else
                {
                    // Tracking off
                    IsPulseGuidingDec = false; // Ensure pulses are off
                    IsPulseGuidingRa = false;
                    if (TrackingSpeak && _trackingMode != TrackingMode.Off) { Synthesizer.Speak(Application.Current.Resources["vceTrackingOff"].ToString()); }
                    _trackingMode = TrackingMode.Off;
                }
                _tracking = value; //off

                SetTracking();
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Has mount position been updated 
        /// </summary>
        public static bool MountPositionUpdated
        {
            get
            {
                lock (MountPositionUpdatedLock)
                {
                    return _mountPositionUpdated;
                }
            }
            set
            {
                lock (MountPositionUpdatedLock)
                {
                    _mountPositionUpdated = value;
                }
            }
        }

        /// <summary>
        /// Requests a fresh position from the mount and waits for it, so client reads
        /// are not up to DisplayInterval old. On timeout the last cached position is used.
        /// </summary>
        /// <param name="waitMs">Maximum time to wait in milliseconds</param>
        /// <returns>True if a fresh position arrived</returns>
        public static bool WaitUpdateMountPosition(int waitMs = 250)
        {
            if (!IsMountRunning) { return false; }

            MountPositionUpdated = false;
            UpdateSteps();
            var stopwatch = Stopwatch.StartNew();
            while (!MountPositionUpdated && stopwatch.ElapsedMilliseconds < waitMs) Thread.Sleep(1);
            if (MountPositionUpdated) { return true; }

            MonitorLog.LogToMonitor(new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Warning,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = "Timeout waiting for position update"
            });
            return false;
        }

        /// <summary>
        /// Current Alt/Az tracking mode - RA/Dec predictor or calculated tracking rate
        /// </summary>
        public static AltAzTrackingType AltAzTrackingMode { get; set; }

        #endregion

        #region Simulator Items

        /// <summary>
        /// Sim GOTO slew
        /// </summary>
        /// <returns></returns>
        private static int SimGoTo(double[] target, bool trackingState, SlewType slewType, CancellationToken token)
        {
            const int success = 0;
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"from|{ActualAxisX}|{ActualAxisY}|to|{target[0]}|{target[1]}|tracking|{trackingState}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            token.ThrowIfCancellationRequested(); // check for a stop
            var simTarget = MapSlewTargetToAxes(target, slewType); // map target to axes
            const int timer = 120; //  stop slew after seconds
            var stopwatch = Stopwatch.StartNew();

            SimTasks(MountTaskName.StopAxes);

            #region First Slew
            token.ThrowIfCancellationRequested(); // check for a stop
            // time could be off a bit may need to deal with each axis separate
            _ = new CmdAxisGoToTarget(0, Axis.Axis1, simTarget[0]);
            _ = new CmdAxisGoToTarget(0, Axis.Axis2, simTarget[1]);

            while (stopwatch.Elapsed.TotalSeconds <= timer)
            {
                Thread.Sleep(50);
                token.ThrowIfCancellationRequested(); // check for a stop

                var statusX = new CmdAxisStatus(MountQueue.NewId, Axis.Axis1);
                var axis1Status = (AxisStatus)MountQueue.GetCommandResult(statusX).Result;
                var axis1Stopped = axis1Status.Stopped;

                Thread.Sleep(50);
                token.ThrowIfCancellationRequested(); // check for a stop

                var statusy = new CmdAxisStatus(MountQueue.NewId, Axis.Axis2);
                var axis2Status = (AxisStatus)MountQueue.GetCommandResult(statusy).Result;
                var axis2Stopped = axis2Status.Stopped;

                if (!axis1Stopped || !axis2Stopped) continue;

                break;
            }
            stopwatch.Stop();

            AxesStopValidate();
            monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"GoToSeconds|{stopwatch.Elapsed.TotalSeconds}|SimTarget|{simTarget[0]}|{simTarget[1]}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            #endregion

            #region Final precision slew
            token.ThrowIfCancellationRequested(); // check for a stop
            if (stopwatch.Elapsed.TotalSeconds <= timer)
                Task.Run(() => SimPrecisionGoto(target, slewType, token)).Wait();
            #endregion

            SimTasks(MountTaskName.StopAxes);//make sure all axes are stopped

            #region Post-slew settle
            // Settle time starts once the mount is fully still, after the precision slew
            if (SlewSettleTime > 0)
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(SlewSettleTime));
                token.ThrowIfCancellationRequested(); // check for a stop
            }
            #endregion

            return success;
        }

        /// <summary>
        /// Performs a final precision slew of the axes to target if necessary.
        /// </summary>
        /// <param name="target"></param>
        /// <param name="slewType"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        private static int SimPrecisionGoto(double[] target, SlewType slewType, CancellationToken token)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"from|({ActualAxisX},{ActualAxisY})|to|({target[0]},{target[1]})"
            };
            MonitorLog.LogToMonitor(monitorItem);

            const int returnCode = 0;
            // var gotoPrecision = SkySettings.GotoPrecision;
            var maxTries = 0;
            double[] deltaDegree = { 0.0, 0.0 };
            double[] gotoPrecision = { ConvertStepsToDegrees(2, 0), ConvertStepsToDegrees(2, 1) };
            const double milliSeconds = 0.001;
            var deltaTime = 75 * milliSeconds; // 75mS for simulator slew

            while (true)
            {
                token.ThrowIfCancellationRequested(); // check for a stop
                if (maxTries > 5) { break; }
                maxTries++;
                if (SkySettings.AlignmentMode == AlignmentModes.algAltAz && slewType == SlewType.SlewRaDec)
                {
                    var nextTime = HiResDateTime.UtcNow.AddMilliseconds(deltaTime);
                    // get predicted RA and Dec at update time
                    var predictorRaDec = SkyPredictor.GetRaDecAtTime(nextTime);
                    // convert to internal Ra and Dec
                    var internalRaDec = Transforms.CoordTypeToInternal(predictorRaDec[0], predictorRaDec[1]);
                    target = new[] { internalRaDec.X, internalRaDec.Y };
                }
                var simTarget = MapSlewTargetToAxes(target, slewType); // map target to axes

                // Calculate error
                var rawPositions = GetRawDegrees();
                if (rawPositions == null || double.IsNaN(rawPositions[0]) || double.IsNaN(rawPositions[1])) { break; }
                deltaDegree[0] = Range.Range180(simTarget[0] - rawPositions[0]);
                deltaDegree[1] = Range.Range180(simTarget[1] - rawPositions[1]);

                var axis1AtTarget = Math.Abs(deltaDegree[0]) < gotoPrecision[0];
                var axis2AtTarget = Math.Abs(deltaDegree[1]) < gotoPrecision[1];
                if (axis1AtTarget && axis2AtTarget) { break; }

                token.ThrowIfCancellationRequested(); // check for a stop
                if (!axis1AtTarget)
                {
                    _ = new CmdAxisGoToTarget(0, Axis.Axis1, simTarget[0]); //move to target RA / Az
                }
                token.ThrowIfCancellationRequested(); // check for a stop
                if (!axis2AtTarget)
                {
                    _ = new CmdAxisGoToTarget(0, Axis.Axis2, simTarget[1]); //move to target Dec / Alt
                }

                // track movement until axes are stopped
                var stopwatch1 = Stopwatch.StartNew();

                var axis1Stopped = false;
                var axis2Stopped = false;

                while (stopwatch1.Elapsed.TotalMilliseconds < 3000)
                {
                    Thread.Sleep(20);
                    token.ThrowIfCancellationRequested(); // check for a stop
                    if (!axis1Stopped)
                    {
                        var status1 = new CmdAxisStatus(MountQueue.NewId, Axis.Axis1);
                        var axis1Status = (AxisStatus)MountQueue.GetCommandResult(status1).Result;
                        axis1Stopped = axis1Status.Stopped;
                    }
                    Thread.Sleep(20);
                    token.ThrowIfCancellationRequested(); // check for a stop
                    if (!axis2Stopped)
                    {
                        var status2 = new CmdAxisStatus(MountQueue.NewId, Axis.Axis2);
                        var axis2Status = (AxisStatus)MountQueue.GetCommandResult(status2).Result;
                        axis2Stopped = axis2Status.Stopped;
                    }
                    if (axis1Stopped && axis2Stopped) { break; }
                }
                stopwatch1.Stop();
                deltaTime = stopwatch1.Elapsed.Milliseconds * milliSeconds;

                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{Util.DegreesToDMS(DeclinationXForm, " ", ":", "", 2)}|Delta|({deltaDegree[0]}, {deltaDegree[1]})|Seconds|{stopwatch1.Elapsed.TotalSeconds}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            return returnCode;
        }

        /// <summary>
        /// Performs a precision slew of axes to pulse target defined by RaDec predictor
        /// </summary>
        /// <param name="token"></param>
        private static void SimPulseGoto(CancellationToken token)
        {
            var maxTries = 0;
            double[] deltaDegree = { 0.0, 0.0 };
            var axis1AtTarget = false;
            var axis2AtTarget = false;
            double[] gotoPrecision = { ConvertStepsToDegrees(2, 0), ConvertStepsToDegrees(2, 1) };
            long loopTime = 75; // 75mS for simulator slew
            try
            {
                while (true)
                {
                    if (maxTries > 5) { break; }
                    maxTries++;
                    double[] simTarget = {0.0, 0.0};

                    // convert target to axis for Ra / Dec slew and calculate tracking rates
                    if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                    {
                        var nextTime = HiResDateTime.UtcNow.AddMilliseconds(loopTime);
                        // get predicted RA and Dec at update time
                        var predictorRaDec = SkyPredictor.GetRaDecAtTime(nextTime);
                        // convert to internal Ra and Dec
                        var internalRaDec = Transforms.CoordTypeToInternal(predictorRaDec[0], predictorRaDec[1]);
                        // convert to axes for Alt Az slew
                        simTarget = MapSlewTargetToAxes(new[] { internalRaDec.X, internalRaDec.Y }, SlewType.SlewRaDec);
                    }

                    // Calculate error
                    var rawPositions = GetRawDegrees();
                    if (rawPositions == null || double.IsNaN(rawPositions[0]) || double.IsNaN(rawPositions[1])) { break; }
                    deltaDegree[0] = Range.Range180(simTarget[0] - rawPositions[0]);
                    deltaDegree[1] = Range.Range180(simTarget[1] - rawPositions[1]);

                    axis1AtTarget = Math.Abs(deltaDegree[0]) < gotoPrecision[0] || axis1AtTarget;
                    axis2AtTarget = Math.Abs(deltaDegree[1]) < gotoPrecision[1] || axis2AtTarget;
                    if (axis1AtTarget && axis2AtTarget) { break; }
                    if (!axis1AtTarget)
                    {
                        token.ThrowIfCancellationRequested();
                        object _ = new CmdAxisGoToTarget(0, Axis.Axis1, simTarget[0]); //move to target RA / Az
                    }
                    if (!axis2AtTarget)
                    {
                        token.ThrowIfCancellationRequested();
                        object _ = new CmdAxisGoToTarget(0, Axis.Axis2, simTarget[1]); //move to target Dec / Alt
                    }

                    // track movement until axes are stopped
                    var stopwatch1 = Stopwatch.StartNew();

                var axis1Stopped = false;
                var axis2Stopped = false;

                while (stopwatch1.Elapsed.TotalMilliseconds < 500)
                    {
                        token.ThrowIfCancellationRequested();
                        Thread.Sleep(100);
                        if (!axis1Stopped)
                        {
                            var status1 = new CmdAxisStatus(MountQueue.NewId, Axis.Axis1);
                            var axis1Status = (AxisStatus)MountQueue.GetCommandResult(status1).Result;
                            axis1Stopped = axis1Status.Stopped;
                        }
                        Thread.Sleep(100);
                        if (!axis2Stopped)
                        {
                            var status2 = new CmdAxisStatus(MountQueue.NewId, Axis.Axis2);
                            var axis2Status = (AxisStatus)MountQueue.GetCommandResult(status2).Result;
                            axis2Stopped = axis2Status.Stopped;
                        }
                        if (axis1Stopped && axis2Stopped) { break; }
                    }
                    stopwatch1.Stop();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Creates tasks that are put in the MountQueue
        /// </summary>
        /// <param name="taskName"></param>
        public static void SimTasks(MountTaskName taskName)
        {
            if (!IsMountRunning) return;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Data,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{taskName}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            switch (SkySettings.Mount)
            {
                case MountType.SkyWatcher:
                    break;
                case MountType.Simulator:
                    switch (taskName)
                    {
                        case MountTaskName.AllowAdvancedCommandSet:
                            break;
                        case MountTaskName.AlternatingPpec:
                            break;
                        case MountTaskName.CanAdvancedCmdSupport:
                            CanAdvancedCmdSupport = false;
                            break;
                        case MountTaskName.CanPpec:
                            CanPPec = false;
                            break;
                        case MountTaskName.CanPolarLed:
                            CanPolarLed = false;
                            break;
                        case MountTaskName.CanHomeSensor:
                            var canHomeCmdA = new GetHomeSensorCapability(MountQueue.NewId);
                            bool.TryParse(Convert.ToString(MountQueue.GetCommandResult(canHomeCmdA).Result), out bool hasHome);
                            CanHomeSensor = hasHome;
                            break;
                        case MountTaskName.DecPulseToGoTo:
                            break;
                        case MountTaskName.Encoders:
                            break;
                        case MountTaskName.FullCurrent:
                            break;
                        case MountTaskName.LoadDefaults:
                            break;
                        case MountTaskName.StopAxes:
                            _ = new CmdAxisStop(0, Axis.Axis1);
                            _ = new CmdAxisStop(0, Axis.Axis2);
                            break;
                        case MountTaskName.InstantStopAxes:
                            break;
                        case MountTaskName.SetSouthernHemisphere:
                            break;
                        case MountTaskName.SyncAxes:
                            var sync = Axes.AxesAppToMount(new[] { _appAxes.X, _appAxes.Y });
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, sync[0]);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, sync[1]);
                            break;
                        case MountTaskName.SyncTarget:
                            // Convert to internal Ra / Dec
                            var a = Transforms.CoordTypeToInternal(TargetRa, TargetDec);
                            // convert target to axis for Ra / Dec sync
                            var targetR = Axes.RaDecToAxesXy(new[] { a.X, a.Y });
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, targetR[0]);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, targetR[1]);
                            break;
                        case MountTaskName.SyncAltAz:
                            var targetA = new[] { _altAzSync.Y, _altAzSync.X };
                            // convert target to axis for Az / Alt sync
                            targetA = Axes.AzAltToAxesXy(targetA);
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, targetA[0]);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, targetA[1]);
                            break;
                        case MountTaskName.MonitorPulse:
                            _ = new CmdSetMonitorPulse(0, MonitorPulse);
                            break;
                        case MountTaskName.Pec:
                            break;
                        case MountTaskName.PecTraining:
                            break;
                        case MountTaskName.Capabilities:
                            Capabilities = @"N/A";
                            break;
                        case MountTaskName.SetSt4Guiderate:
                            break;
                        case MountTaskName.SetSnapPort1:
                            _ = new CmdSnapPort(0, 1, SnapPort1);
                            SnapPort1Result = false;
                            break;
                        case MountTaskName.SetSnapPort2:
                            _ = new CmdSnapPort(0, 2, SnapPort2);
                            SnapPort2Result = true;
                            break;
                        case MountTaskName.MountName:
                            var mountName = new CmdMountName(MountQueue.NewId);
                            MountName = (string)MountQueue.GetCommandResult(mountName).Result;
                            break;
                        case MountTaskName.GetAxisVersions:
                            break;
                        case MountTaskName.GetAxisStrVersions:
                            break;
                        case MountTaskName.MountVersion:
                            var mountVersion = new CmdMountVersion(MountQueue.NewId);
                            MountVersion = (string)MountQueue.GetCommandResult(mountVersion).Result;
                            break;
                        case MountTaskName.StepsPerRevolution:
                            var spr = new CmdSpr(MountQueue.NewId);
                            var sprNum = (long)MountQueue.GetCommandResult(spr).Result;
                            StepsPerRevolution = new[] { sprNum, sprNum };
                            break;
                        case MountTaskName.StepsWormPerRevolution:
                            var spw = new CmdSpw(MountQueue.NewId);
                            var spwNum = (double)MountQueue.GetCommandResult(spw).Result;
                            StepsWormPerRevolution = new[] { spwNum, spwNum };
                            break;
                        case MountTaskName.SetHomePositions:
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, HomeAxes.X);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, HomeAxes.Y);
                            break;
                        case MountTaskName.GetFactorStep:
                            var factorStep = new CmdFactorSteps(MountQueue.NewId);
                            FactorStep[0] = (double)MountQueue.GetCommandResult(factorStep).Result;
                            FactorStep[1] = FactorStep[0];
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(taskName), taskName, null);
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        #endregion

        #region SkyWatcher Items

        private static Vector _trackingOffsetRate;

        /// <summary>
        /// Custom Tracking Offset for RA calculate into arc seconds per sec
        /// </summary>
        public static double TrackingOffsetRaRate
        {
            get => _trackingOffsetRate.X;
            private set => _trackingOffsetRate.X = value;
        }

        /// <summary>
        /// Custom Tracking Offset for Dec calculate into arc seconds per sec
        /// </summary>
        public static double TrackingOffsetDecRate
        {
            get => _trackingOffsetRate.Y;
            private set => _trackingOffsetRate.Y = value;
        }

        /// <summary>
        /// Adjust tracking rate for Custom Mount Gearing Offset settings
        /// </summary>
        /// <returns>difference in rates</returns>
        private static void CalcCustomTrackingOffset()
        {
            _trackingOffsetRate = new Vector(0.0, 0.0);

            //calculate mount sidereal :I, add offset to :I, Calculate new rate, Add rate difference to rate
            if (SkySettings.Mount != MountType.SkyWatcher) { return; } //only use for sky watcher mounts

            if (SkySettings.CustomGearing == false) { return; }

            var ratioFactor = (double)StepsTimeFreq[0] / StepsPerRevolution[0] * 1296000.0;  //generic factor for calc
            var siderealI = ratioFactor / SiderealRate;
            siderealI += SkySettings.CustomRaTrackingOffset;  //calc :I and add offset
            var newRate = ratioFactor / siderealI; //calc new rate from offset
            TrackingOffsetRaRate = SiderealRate - newRate;

            ratioFactor = (double)StepsTimeFreq[1] / StepsPerRevolution[1] * 1296000.0;  //generic factor for calc
            siderealI = ratioFactor / SiderealRate;
            siderealI += SkySettings.CustomDecTrackingOffset;  //calc :I and add offset
            newRate = ratioFactor / siderealI; //calc new rate from offset
            TrackingOffsetDecRate = SiderealRate - newRate;

            var monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"{TrackingOffsetRaRate}|{TrackingOffsetDecRate}" };
            MonitorLog.LogToMonitor(monitorItem);

        }

        // used to combine multiple sources for a single slew rate
        // include tracking, hand controller, etc.
        private static Vector _skyHcRate;
        private static Vector _skyTrackingRate;
        private static readonly int[] SkyTrackingOffset = { 0, 0 }; // Store for custom mount :I offset

        /// <summary>
        /// combines multiple Ra and Dec rates for a single slew rate
        /// </summary>
        /// <returns></returns>
        private static Vector SkyGetRate()
        {
            var change = new Vector();

            change += _skyTrackingRate; // Tracking
            change += _skyHcRate; // Hand controller
            // Primary axis
            change.X += RateMovePrimaryAxis;
            change.X += SkySettings.AlignmentMode != AlignmentModes.algAltAz ? GetRaRateDirection(RateRa) : 0;
            // Secondary axis
            change.Y += RateMoveSecondaryAxis;
            change.Y += SkySettings.AlignmentMode != AlignmentModes.algAltAz ? GetDecRateDirection(RateDec) : 0;

            CheckAxisLimits();

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Data,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{change}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            return change;
        }

        /// <summary>
        /// SkyWatcher GOTO slew
        /// </summary>
        /// <returns></returns>
        private static int SkyGoTo(double[] target, bool trackingState, SlewType slewType, CancellationToken token)
        {
            const int success = 0;
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"from|{ActualAxisX}|{ActualAxisY}|to|{target[0]}|{target[1]}|tracking|{trackingState}|slewing|{slewType}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            token.ThrowIfCancellationRequested(); // check for a stop

            var skyTarget = MapSlewTargetToAxes(target, slewType); // map target to axes
            // var skyTarget = AxesX.SelectPosition(target, slewType, new[] { ActualAxisX, ActualAxisY }, SkyServer.FlipOnNextGoto);
            const int timer = 240; // stop goto after timer
            var stopwatch = Stopwatch.StartNew();

            SkyTasks(MountTaskName.StopAxes);

            #region First Slew
            token.ThrowIfCancellationRequested(); // check for a stop
            // time could be off a bit may need to deal with each axis separate
            _ = new SkyAxisGoToTarget(0, AxisId.Axis1, skyTarget[0]);
            _ = new SkyAxisGoToTarget(0, AxisId.Axis2, skyTarget[1]);
            var axis1Stopped = false;
            var axis2Stopped = false;

            while (stopwatch.Elapsed.TotalSeconds <= timer)
            {
                if (!axis1Stopped)
                {
                    token.WaitHandle.WaitOne(250);
                    token.ThrowIfCancellationRequested(); // check for a stop

                    var statusX = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis1);
                    var x = SkyQueue.GetCommandResult(statusX);
                    axis1Stopped = Convert.ToBoolean(x.Result);
                }

                if (!axis2Stopped)
                {
                    token.WaitHandle.WaitOne(250);
                    token.ThrowIfCancellationRequested(); // check for a stop

                    var statusY = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis2);
                    var y = SkyQueue.GetCommandResult(statusY);
                    axis2Stopped = Convert.ToBoolean(y.Result);
                }

                if (!axis1Stopped || !axis2Stopped) { continue; }

                break;
            }
            stopwatch.Stop();
            AxesStopValidate();
            monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Current|{Util.HoursToHMS(RightAscensionXForm, "h ", ":", "", 2)}|{Util.DegreesToDMS(DeclinationXForm, " ", ":", "", 2)}|Seconds|{stopwatch.Elapsed.TotalSeconds}|Target|{target[0]}|{target[1]}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            #endregion

            #region Final precision slew
            token.ThrowIfCancellationRequested(); // check for a stop
            if (stopwatch.Elapsed.TotalSeconds <= timer)
                Task.Run(() => SkyPrecisionGoto(target, slewType, token)).Wait();
            #endregion

            SkyTasks(MountTaskName.StopAxes); //make sure all axes are stopped

            #region Post-slew settle
            // Settle time starts once the mount is fully still, after the precision slew
            if (SlewSettleTime > 0)
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(SlewSettleTime));
                token.ThrowIfCancellationRequested(); // check for a stop
            }
            #endregion

            return success;
        }

        /// <summary>
        /// Performs a final precision slew of the axes to target if necessary.
        /// On entry both axes are stopped from SkyGoTo
        /// </summary>
        /// <param name="target"></param>
        /// <param name="slewType"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        private static int SkyPrecisionGoto(double[] target, SlewType slewType, CancellationToken token)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"from|({ActualAxisX},{ActualAxisY})|to|({target[0]},{target[1]})"
            };
            MonitorLog.LogToMonitor(monitorItem);

            const int returnCode = 0;
            var maxtries = 0;
            double[] deltaDegree = { 0.0, 0.0 };
            var axis1AtTarget = false;
            var axis2AtTarget = false;

            // double[] gotoPrecision = { ConvertStepsToDegrees(2, 0), ConvertStepsToDegrees(2, 1) };
            double[] gotoPrecision = { SkySettings.GotoPrecision, SkySettings.GotoPrecision };
            long loopTime = 800;
            while (true)
            {
                token.ThrowIfCancellationRequested(); // check for a stop
                // start loop timer
                var loopTimer = Stopwatch.StartNew();
                // Update mount position
                MountPositionUpdated = false;
                UpdateSteps();
                while (!MountPositionUpdated) Thread.Sleep(10);
                // Check for max tries or no change and exit
                if (maxtries >= 5) { break; }
                maxtries++;

                if (SkySettings.AlignmentMode == AlignmentModes.algAltAz && slewType == SlewType.SlewRaDec)
                {
                    var nextTime = HiResDateTime.UtcNow.AddMilliseconds(loopTime);
                    // get predicted RA and Dec at update time
                    var predictorRaDec = SkyPredictor.GetRaDecAtTime(nextTime);
                    // convert to internal Ra and Dec
                    var internalRaDec = Transforms.CoordTypeToInternal(predictorRaDec[0], predictorRaDec[1]);
                    target = new[] { internalRaDec.X, internalRaDec.Y };
                }
                var skyTarget = MapSlewTargetToAxes(target, slewType); // map target to axes
                //var skyTarget = AxesX.SelectPosition(target, slewType, new[] { ActualAxisX, ActualAxisY }, SkyServer.FlipOnNextGoto);

                // Calculate error
                var rawPositions = GetRawDegrees();
                deltaDegree[0] = Range.Range180((skyTarget[0] - rawPositions[0]));
                deltaDegree[1] = Range.Range180(skyTarget[1] - rawPositions[1]);

                axis1AtTarget = Math.Abs(deltaDegree[0]) < gotoPrecision[0] || axis1AtTarget;
                axis2AtTarget = Math.Abs(deltaDegree[1]) < gotoPrecision[1] || axis2AtTarget;
                if (axis1AtTarget && axis2AtTarget) { break; }

                token.ThrowIfCancellationRequested(); // check for a stop
                if (!axis1AtTarget)
                {
                    skyTarget[0] += 0.25 * deltaDegree[0];
                    _ = new SkyAxisGoToTarget(0, AxisId.Axis1, skyTarget[0]); //move to target RA / Az
                }
                var axis1Done = axis1AtTarget;
                while (loopTimer.Elapsed.TotalMilliseconds < 3000)
                {
                    Thread.Sleep(30);
                    if (token.IsCancellationRequested) { break; } // check for a stop
                    if (!axis1Done)
                    {
                        var status1 = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis1);
                        axis1Done = Convert.ToBoolean(SkyQueue.GetCommandResult(status1).Result);
                    }
                    if (axis1Done) { break; }
                }

                if (!axis2AtTarget)
                {
                    skyTarget[1] += 0.1 * deltaDegree[1];
                    token.ThrowIfCancellationRequested(); // check for a stop
                    _ = new SkyAxisGoToTarget(0, AxisId.Axis2, skyTarget[1]); //move to target Dec / Alt
                }
                var axis2Done = axis2AtTarget;
                while (loopTimer.Elapsed.TotalMilliseconds < 3000)
                {
                    Thread.Sleep(30);
                    token.ThrowIfCancellationRequested(); // check for a stop
                    if (!axis2Done)
                    {
                        var status2 = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis2);
                        axis2Done = Convert.ToBoolean(SkyQueue.GetCommandResult(status2).Result);
                    }
                    if (axis2Done) { break; }
                }
                loopTimer.Stop();
                loopTime = loopTimer.ElapsedMilliseconds;

                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{Util.HoursToHMS(RightAscensionXForm, "h ", ":", "", 2)}|" +
                        $"{Util.DegreesToDMS(DeclinationXForm, " ", ":", "", 2)}" +
                        $"|Delta|{deltaDegree[0]}|{deltaDegree[1]}" +
                        $"|Seconds|{loopTimer.Elapsed.TotalSeconds}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            return returnCode;
        }

        /// <summary>
        /// Performs a precision slew of axes to pulse target defined by RaDec predictor
        /// </summary>
        /// <param name="token"></param>
        private static void SkyPulseGoto(CancellationToken token)
        {
            var maxTries = 0;
            double[] deltaDegree = { 0.0, 0.0 };
            var axis1AtTarget = false;
            var axis2AtTarget = false;

            // double[] gotoPrecision = { ConvertStepsToDegrees(2, 0), ConvertStepsToDegrees(2, 1) };
            double[] gotoPrecision = { SkySettings.GotoPrecision, SkySettings.GotoPrecision };
            long loopTime = 400;
            try
            {
                while (true)
                {
                    // start loop timer
                    var loopTimer = Stopwatch.StartNew();
                    // Update mount position
                    MountPositionUpdated = false;
                    UpdateSteps();
                    while (!MountPositionUpdated) Thread.Sleep(10);
                    // Check for max tries or no change and exit
                    if (maxTries >= 5) { break; }
                    maxTries++;
                    double[] skyTarget = {0.0, 0.0};

                    // convert target to axis for Ra / Dec slew and calculate tracking rates
                    if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                    {
                        var nextTime = HiResDateTime.UtcNow.AddMilliseconds(loopTime);
                        // get predicted RA and Dec at update time
                        var predictorRaDec = SkyPredictor.GetRaDecAtTime(nextTime);
                        // convert to internal Ra and Dec
                        var internalRaDec = Transforms.CoordTypeToInternal(predictorRaDec[0], predictorRaDec[1]);
                        // convert to axes for Alt Az slew
                        skyTarget = MapSlewTargetToAxes(new[] { internalRaDec.X, internalRaDec.Y }, SlewType.SlewRaDec);
                    }
                    // Calculate error
                    var rawPositions = GetRawDegrees();
                    if (rawPositions == null || double.IsNaN(rawPositions[0]) || double.IsNaN(rawPositions[1])) { break; }
                    deltaDegree[0] = skyTarget[0] - rawPositions[0];
                    deltaDegree[1] = skyTarget[1] - rawPositions[1];

                    axis1AtTarget = Math.Abs(deltaDegree[0]) < gotoPrecision[0] || axis1AtTarget;
                    axis2AtTarget = Math.Abs(deltaDegree[1]) < gotoPrecision[1] || axis2AtTarget;
                    if (axis1AtTarget && axis2AtTarget) { break; }

                    if (!axis1AtTarget)
                    {
                        token.ThrowIfCancellationRequested();
                        object _ = new SkyAxisGoToTarget(0, AxisId.Axis1, skyTarget[0]); //move to target RA / Az
                    }
                    var axis1Done = axis1AtTarget;
                    while (loopTimer.Elapsed.TotalMilliseconds < 3000)
                    {
                        if (SlewState == SlewType.SlewNone) { break; }

                        Thread.Sleep(30);
                        token.ThrowIfCancellationRequested();

                        if (!axis1Done)
                        {
                            var status1 = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis1);
                            axis1Done = Convert.ToBoolean(SkyQueue.GetCommandResult(status1).Result);
                        }
                        if (axis1Done) { break; }
                    }

                    if (!axis2AtTarget)
                    {
                        token.ThrowIfCancellationRequested();
                        object _ = new SkyAxisGoToTarget(0, AxisId.Axis2, skyTarget[1]); //move to target Dec / Alt // no 0.1*deltaDegree[0]
                    }
                    var axis2Done = axis2AtTarget;
                    while (loopTimer.Elapsed.TotalMilliseconds < 3000)
                    {
                        if (SlewState == SlewType.SlewNone) { break; }

                        Thread.Sleep(30);
                        token.ThrowIfCancellationRequested();

                        if (!axis2Done)
                        {
                            var status2 = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis2);
                            axis2Done = Convert.ToBoolean(SkyQueue.GetCommandResult(status2).Result);
                        }
                        if (axis2Done) { break; }
                    }
                    loopTimer.Stop();
                    loopTime = loopTimer.ElapsedMilliseconds;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Creates tasks that are put in the SkyQueue
        /// </summary>
        /// <param name="taskName"></param>
        public static void SkyTasks(MountTaskName taskName)
        {
            if (!IsMountRunning) { return; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{taskName}"
            };

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    break;
                case MountType.SkyWatcher:
                    switch (taskName)
                    {
                        case MountTaskName.AllowAdvancedCommandSet:
                            _ = new SkyAllowAdvancedCommandSet(0, SkySettings.AllowAdvancedCommandSet);
                            break;
                        case MountTaskName.AlternatingPpec:
                            _ = new SkySetAlternatingPPec(0, SkySettings.AlternatingPPec);
                            break;
                        case MountTaskName.DecPulseToGoTo:
                            _ = new SkySetDecPulseToGoTo(0, SkySettings.DecPulseToGoTo);
                            break;
                        case MountTaskName.CanAdvancedCmdSupport:
                            var skyCanAdvanced = new SkyGetAdvancedCmdSupport(SkyQueue.NewId);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(skyCanAdvanced).Result), out bool pAdvancedResult);
                            CanAdvancedCmdSupport = pAdvancedResult;
                            break;
                        case MountTaskName.CanPpec:
                            var skyMountCanPPec = new SkyCanPPec(SkyQueue.NewId);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(skyMountCanPPec).Result), out bool pPecResult);
                            CanPPec = pPecResult;
                            break;
                        case MountTaskName.CanPolarLed:
                            var skyCanPolarLed = new SkyCanPolarLed(SkyQueue.NewId);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(skyCanPolarLed).Result), out bool polarLedResult);
                            CanPolarLed = polarLedResult;
                            break;
                        case MountTaskName.CanHomeSensor:
                            var canHomeSky = new SkyCanHomeSensors(SkyQueue.NewId);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(canHomeSky).Result), out bool homeSensorResult);
                            CanHomeSensor = homeSensorResult;
                            break;
                        case MountTaskName.Capabilities:
                            var skyCap = new SkyGetCapabilities(SkyQueue.NewId);
                            Capabilities = (string)SkyQueue.GetCommandResult(skyCap).Result;
                            break;
                        case MountTaskName.Encoders:
                            _ = new SkySetEncoder(0, AxisId.Axis1, SkySettings.Encoders);
                            _ = new SkySetEncoder(0, AxisId.Axis2, SkySettings.Encoders);
                            break;
                        case MountTaskName.FullCurrent:
                            _ = new SkySetFullCurrent(0, AxisId.Axis1, SkySettings.FullCurrent);
                            _ = new SkySetFullCurrent(0, AxisId.Axis2, SkySettings.FullCurrent);
                            break;
                        case MountTaskName.GetFactorStep:
                            var skyFactor = new SkyGetFactorStepToRad(SkyQueue.NewId);
                            FactorStep = (double[])SkyQueue.GetCommandResult(skyFactor).Result;
                            break;
                        case MountTaskName.LoadDefaults:
                            _ = new SkyLoadDefaultMountSettings(0);
                            break;
                        case MountTaskName.InstantStopAxes:
                            _ = new SkyAxisStopInstant(0, AxisId.Axis1);
                            _ = new SkyAxisStopInstant(0, AxisId.Axis2);
                            break;
                        case MountTaskName.MinPulseRa:
                            _ = new SkySetMinPulseDuration(0, AxisId.Axis1, SkySettings.MinPulseRa);
                            break;
                        case MountTaskName.MinPulseDec:
                            _ = new SkySetMinPulseDuration(0, AxisId.Axis2, SkySettings.MinPulseDec);
                            break;
                        case MountTaskName.MonitorPulse:
                            _ = new SkySetMonitorPulse(0, MonitorPulse);
                            break;
                        case MountTaskName.PecTraining:
                            _ = new SkySetPPecTrain(0, AxisId.Axis1, PecTraining);
                            break;
                        case MountTaskName.Pec:
                            var ppeOcn = new SkySetPPec(SkyQueue.NewId, AxisId.Axis1, SkySettings.PPecOn);
                            var pPecOnStr = (string)SkyQueue.GetCommandResult(ppeOcn).Result;
                            if (string.IsNullOrEmpty(pPecOnStr))
                            {
                                SkySettings.PPecOn = false;
                                break;
                            }
                            if (pPecOnStr.Contains("!")) { SkySettings.PPecOn = false; break; }
                            // Precaution: re-send the RA tracking rate after a pPEC change while tracking.
                            // One unreproduced report (EQ8-R Pro, MC015 fw 3.45) of RA running ~6.8% fast
                            // after pPEC was switched off while tracking. Skipped during slews and RA pulses
                            // so guide corrections are not cut short.
                            if (Tracking && !IsSlewing && !IsPulseGuidingRa)
                            {
                                SetTracking(updateAxis2: false);
                            }
                            break;
                        case MountTaskName.PolarLedLevel:
                            if (SkySettings.PolarLedLevel < 0 || SkySettings.PolarLedLevel > 255) { return; }
                            _ = new SkySetPolarLedLevel(0, AxisId.Axis1, SkySettings.PolarLedLevel);
                            break;
                        case MountTaskName.StopAxes:
                            _ = new SkyAxisStop(0, AxisId.Axis1);
                            _ = new SkyAxisStop(0, AxisId.Axis2);
                            break;
                        case MountTaskName.SetSt4Guiderate:
                            _ = new SkySetSt4GuideRate(0, SkySettings.St4GuideRate);
                            break;
                        case MountTaskName.SetSouthernHemisphere:
                            _ = new SkySetSouthernHemisphere(SkyQueue.NewId, SouthernHemisphere);
                            break;
                        case MountTaskName.SetSnapPort1:
                            var sp1 = new SkySetSnapPort(SkyQueue.NewId, 1, SnapPort1);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(sp1).Result), out bool port1Result);
                            SnapPort1Result = port1Result;
                            break;
                        case MountTaskName.SetSnapPort2:
                            var sp2 = new SkySetSnapPort(SkyQueue.NewId, 2, SnapPort2);
                            bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(sp2).Result), out bool port2Result);
                            SnapPort2Result = port2Result;
                            break;
                        case MountTaskName.SyncAxes:
                            var sync = Axes.AxesAppToMount(new[] { _appAxes.X, _appAxes.Y });
                            _ = new SkySyncAxis(0, AxisId.Axis1, sync[0]);
                            _ = new SkySyncAxis(0, AxisId.Axis2, sync[1]);
                            monitorItem.Message += $",{_appAxes.X}|{_appAxes.Y}|{sync[0]}|{sync[1]}";
                            MonitorLog.LogToMonitor(monitorItem);
                            break;
                        case MountTaskName.SyncTarget:
                            // convert target to internal Ra / Dec
                            var a = Transforms.CoordTypeToInternal(TargetRa, TargetDec);
                            // convert target to axis for Ra / Dec sync
                            var targetR = Axes.RaDecToAxesXy(new[] { a.X, a.Y });
                            _ = new SkySyncAxis(0, AxisId.Axis1, targetR[0]);
                            _ = new SkySyncAxis(0, AxisId.Axis2, targetR[1]);
                            monitorItem.Message += $",{Util.HoursToHMS(a.X, "h ", ":", "", 2)}|{Util.DegreesToDMS(a.Y, " ", ":", "", 2)}|{targetR[0]}|{targetR[1]}";
                            MonitorLog.LogToMonitor(monitorItem);
                            break;
                        case MountTaskName.SyncAltAz:
                            var targetA = new[] { _altAzSync.Y, _altAzSync.X };
                            // convert target to axis for Az / Alt sync
                            targetA = Axes.AzAltToAxesXy(targetA);
                            _ = new SkySyncAxis(0, AxisId.Axis1, targetA[0]);
                            _ = new SkySyncAxis(0, AxisId.Axis2, targetA[1]);
                            monitorItem.Message += $",{_altAzSync.Y}|{_altAzSync.X}|{targetA[0]}|{targetA[1]}";
                            MonitorLog.LogToMonitor(monitorItem);
                            break;
                        case MountTaskName.GetAxisVersions:
                            var skyAxisVersions = new SkyGetAxisStringVersions(SkyQueue.NewId);
                            // Not used atm
                            AxesVersion = (string[])SkyQueue.GetCommandResult(skyAxisVersions).Result;
                            break;
                        case MountTaskName.GetAxisStrVersions:
                            var skyAxisStrVersions = new SkyGetAxisStringVersions(SkyQueue.NewId);
                            // Not used atm
                            _ = (string)SkyQueue.GetCommandResult(skyAxisStrVersions).Result;
                            break;
                        case MountTaskName.MountName:
                            var skyMountType = new SkyMountType(SkyQueue.NewId);
                            MountName = (string)SkyQueue.GetCommandResult(skyMountType).Result;
                            break;
                        case MountTaskName.MountVersion:
                            var skyMountVersion = new SkyMountVersion(SkyQueue.NewId);
                            MountVersion = (string)SkyQueue.GetCommandResult(skyMountVersion).Result;
                            break;
                        case MountTaskName.StepsPerRevolution:
                            var skyMountRevolutions = new SkyGetStepsPerRevolution(SkyQueue.NewId);
                            StepsPerRevolution = (long[])SkyQueue.GetCommandResult(skyMountRevolutions).Result;
                            break;
                        case MountTaskName.StepsWormPerRevolution:
                            var skyWormRevolutions1 = new SkyGetPecPeriod(SkyQueue.NewId, AxisId.Axis1);
                            StepsWormPerRevolution[0] = (double)SkyQueue.GetCommandResult(skyWormRevolutions1).Result;
                            var skyWormRevolutions2 = new SkyGetPecPeriod(SkyQueue.NewId, AxisId.Axis2);
                            StepsWormPerRevolution[1] = (double)SkyQueue.GetCommandResult(skyWormRevolutions2).Result;
                            break;
                        case MountTaskName.StepTimeFreq:
                            var skyStepTimeFreq = new SkyGetStepTimeFreq(SkyQueue.NewId);
                            StepsTimeFreq = (long[])SkyQueue.GetCommandResult(skyStepTimeFreq).Result;
                            break;
                        case MountTaskName.SetHomePositions:
                            _ = new SkySetAxisPosition(0, AxisId.Axis1, HomeAxes.X);
                            _ = new SkySetAxisPosition(0, AxisId.Axis2, HomeAxes.Y);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Handles MountControlException and SkyServerException
        /// </summary>
        /// <param name="ex"></param>
        public static void SkyErrorHandler(Exception ex)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Error,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{ex.Message}|{ex.StackTrace}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            var exType = ex.GetType().ToString().Trim();
            if (ShouldSuppressResumeTransportErrors && IsRecoveryRelatedTransportException(ex))
            {
                var recoveryMonitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"RecoveryWindow|{exType}|{ex.Message}"
                };
                MonitorLog.LogToMonitor(recoveryMonitorItem);
                return;
            }

            if (IsSlewing) { SlewFault = ex; }
            SerialIoFailed = true;
            AlertState = true;
            switch (exType)
            {
                case "GS.SkyWatcher.MountControlException":
                    var mountErr = (MountControlException)ex;
                    switch (mountErr.ErrorCode)
                    {
                        case SkyWatcher.ErrorCode.ErrInvalidId:
                        case SkyWatcher.ErrorCode.ErrAlreadyConnected:
                        case SkyWatcher.ErrorCode.ErrNotConnected:
                        case SkyWatcher.ErrorCode.ErrInvalidData:
                        case SkyWatcher.ErrorCode.ErrSerialPortBusy:
                        case SkyWatcher.ErrorCode.ErrMountNotFound:
                        case SkyWatcher.ErrorCode.ErrNoResponseAxis1:
                        case SkyWatcher.ErrorCode.ErrNoResponseAxis2:
                        case SkyWatcher.ErrorCode.ErrAxisBusy:
                        case SkyWatcher.ErrorCode.ErrMaxPitch:
                        case SkyWatcher.ErrorCode.ErrMinPitch:
                        case SkyWatcher.ErrorCode.ErrUserInterrupt:
                        case SkyWatcher.ErrorCode.ErrAlignFailed:
                        case SkyWatcher.ErrorCode.ErrUnimplemented:
                        case SkyWatcher.ErrorCode.ErrWrongAlignmentData:
                        case SkyWatcher.ErrorCode.ErrQueueFailed:
                        case SkyWatcher.ErrorCode.ErrTooManyRetries:
                            IsMountRunning = false;
                            MountError = mountErr;
                            break;
                        default:
                            IsMountRunning = false;
                            MountError = mountErr;
                            break;
                    }

                    break;
                case "GS.Server.SkyTelescope.SkyServerException":
                    var skyErr = (SkyServerException)ex;
                    switch (skyErr.ErrorCode)
                    {
                        case ErrorCode.ErrMount:
                        case ErrorCode.ErrExecutingCommand:
                        case ErrorCode.ErrUnableToDeqeue:
                        case ErrorCode.ErrSerialFailed:
                            IsMountRunning = false;
                            MountError = skyErr;
                            break;
                        default:
                            IsMountRunning = false;
                            MountError = skyErr;
                            break;
                    }

                    break;
                default:
                    MountError = ex;
                    IsMountRunning = false;
                    break;
            }
        }

        private static bool IsRecoveryRelatedTransportException(Exception ex)
        {
            var mountErr = ex as MountControlException;
            if (mountErr != null)
            {
                switch (mountErr.ErrorCode)
                {
                    case SkyWatcher.ErrorCode.ErrNotConnected:
                    case SkyWatcher.ErrorCode.ErrNoResponseAxis1:
                    case SkyWatcher.ErrorCode.ErrNoResponseAxis2:
                    case SkyWatcher.ErrorCode.ErrSerialPortBusy:
                    case SkyWatcher.ErrorCode.ErrQueueFailed:
                    case SkyWatcher.ErrorCode.ErrTooManyRetries:
                        return true;
                }
            }

            var skyErr = ex as SkyServerException;
            if (skyErr != null)
            {
                switch (skyErr.ErrorCode)
                {
                    case ErrorCode.ErrMount:
                    case ErrorCode.ErrExecutingCommand:
                    case ErrorCode.ErrUnableToDeqeue:
                    case ErrorCode.ErrSerialFailed:
                        return true;
                }
            }

            return ex is TimeoutException || ex is IOException;
        }

        /// <summary>
        /// Checks command object for errors and unsuccessful execution
        /// </summary>
        /// <param name="command"></param>
        /// <returns>true for errors found and not successful</returns>
        private static bool CheckSkyErrors(ISkyCommand command)
        {
            if (command.Exception != null)
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{command.Successful}|{command.Exception.Message}|{command.Exception.StackTrace}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            return !command.Successful || command.Exception != null;
        }

        #endregion

        #region Shared Mount Items

        /// <summary>
        /// Asynchronously aborts the current slew operation of the mount.
        /// Telescope V4 requires asynchronous operation for aborting a slew.
        /// </summary>
        /// <param name="speak">A value indicating whether a verbal notification should be provided upon aborting the slew.  <see
        /// langword="true"/> to enable verbal notification; otherwise, <see langword="false"/>.</param>
        public static void AbortSlewAsync(bool speak)
        {
            lock (AbortSlewLock)
            {
                if (_abortSlewInProgress || !IsMountRunning) return;
                if (SlewState == SlewType.SlewNone && !IsSlewing && !MoveAxisActive &&
                    !MovePrimaryAxisActive && !MoveSecondaryAxisActive && !IsAutoHomeRunning &&
                    _ctsGoTo == null && _ctsPulseGuideRa == null && _ctsPulseGuideDec == null &&
                    _ctsHcPulseGuide == null) return;

                _abortSlewInProgress = true;
                try
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            AbortSlew(speak, null, true);
                        }
                        catch (Exception ex)
                        {
                            SlewFault = ex;
                            MonitorLog.LogToMonitor(new MonitorEntry
                            {
                                Datetime = HiResDateTime.UtcNow,
                                Device = MonitorDevice.Server,
                                Category = MonitorCategory.Server,
                                Type = MonitorType.Error,
                                Method = nameof(AbortSlewAsync),
                                Thread = Thread.CurrentThread.ManagedThreadId,
                                Message = $"Abort slew failed|{ex.Message}|{ex.StackTrace}"
                            });
                        }
                        finally
                        {
                            _abortSlewInProgress = false;
                        }
                    });
                }
                catch
                {
                    _abortSlewInProgress = false;
                    throw;
                }
            }
        }

        /// <summary>
        /// Abort Slew in a normal motion
        /// </summary>
        public static void AbortSlew(bool speak, EventWaitHandle abortSlewStarted = null, bool confirmStop = false)
        {
            if (!IsMountRunning)
            {
                if (confirmStop) throw new InvalidOperationException("Mount stopped before abort slew completed.");
                if (abortSlewStarted == null) return;
                abortSlewStarted.Set();
                return;
            }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{SlewState}|{Tracking}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            if (abortSlewStarted == null)
            {
            }
            else
            {
                abortSlewStarted.Set();
            }

            //IsSlewing = false;
            var tracking = Tracking || SlewState == SlewType.SlewRaDec;
            Tracking = false; //added back in for spec "Tracking is returned to its pre-slew state"
            if (confirmStop && IsAutoHomeRunning) AutoHomeStop = true;
            CancelAllAsync();
            // Stop all MoveAxis commands
            MoveAxisActive = false;
            RateMovePrimaryAxis = 0.0;
            RateMoveSecondaryAxis = 0.0;
            _rateRaDec = new Vector(0, 0);

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    SimTasks(MountTaskName.StopAxes);
                    break;
                case MountType.SkyWatcher:
                    SkyTasks(MountTaskName.StopAxes);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            if (confirmStop)
            {
                var stopwatch = Stopwatch.StartNew();
                while ((_ctsGoTo != null || IsAutoHomeRunning) && stopwatch.ElapsedMilliseconds < 10000)
                {
                    Thread.Sleep(10);
                }
                if (_ctsGoTo != null || IsAutoHomeRunning)
                    throw new TimeoutException("Abort slew timed out waiting for motion cancellation.");
                if (!IsMountRunning) throw new InvalidOperationException("Mount stopped before abort slew completed.");
                Tracking = false;
                if (!AxesStopValidate()) throw new TimeoutException("Abort slew timed out waiting for the axes to stop.");
                if (!IsMountRunning) throw new InvalidOperationException("Mount stopped before abort slew completed.");
            }
            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
            {
                if (!confirmStop) AxesStopValidate();
                // wait for the move to stop - physical overrun
                //var trackingRate = SkyGetRate();
                AxesRateOfChange.Reset();
                var stopwatch = Stopwatch.StartNew();
                do
                {
                    // Update mount velocity
                    MountPositionUpdated = false;
                    UpdateSteps();
                    while (!MountPositionUpdated)
                    {
                        if (confirmStop && (!IsMountRunning || stopwatch.ElapsedMilliseconds >= 10000))
                            throw new TimeoutException("Abort slew timed out waiting for a mount position update.");
                        Thread.Sleep(50);
                    }
                    AxesRateOfChange.Update(_actualAxisX, _actualAxisY, HiResDateTime.UtcNow);
                    if (confirmStop && stopwatch.ElapsedMilliseconds >= 10000 && AxesRateOfChange.AxisVelocity.Length > 0)
                        throw new TimeoutException("Abort slew timed out waiting for motion to stop.");
                } while (AxesRateOfChange.AxisVelocity.Length > 0);
                SkyPredictor.Set(RightAscensionXForm, DeclinationXForm);
            }
            TrackingSpeak = false;
            Tracking = tracking;
            TrackingSpeak = true;

            if (speak) { Synthesizer.Speak(Application.Current.Resources["vceAbortSlew"].ToString()); }
        }

        /// <summary>
        /// Auto home, Slew home based on mount's home sensor
        /// </summary>
        public static async void AutoHomeAsync(int degreeLimit = 100, int offSetDec = 0)
        {
            try
            {
                if (!IsMountRunning) return;
                IsAutoHomeRunning = true;
                LastAutoHomeError = null;

                MonitorLog.LogToMonitor(new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = "Started"
                });

                if (degreeLimit < 20) degreeLimit = 100;
                AutoHomeProgressBar = 0;
                var encoderTemp = SkySettings.Encoders;
                if (Tracking) Tracking = false;
                Synthesizer.Speak(Application.Current.Resources["btnAutoHomeStart"].ToString());
                Synthesizer.VoicePause = true;

                AutoHomeResult raResult, decResult;

                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        var autoHomeSim = new AutoHomeSim();
                        raResult = await Task.Run(() => autoHomeSim.StartAutoHome(Axis.Axis1, degreeLimit));
                        AutoHomeProgressBar = 50;
                        decResult = await Task.Run(() => autoHomeSim.StartAutoHome(Axis.Axis2, degreeLimit, offSetDec));
                        break;
                    case MountType.SkyWatcher:
                        var autoHomeSky = new AutoHomeSky();
                        raResult = await Task.Run(() => autoHomeSky.StartAutoHome(AxisId.Axis1, degreeLimit));
                        AutoHomeProgressBar = 50;
                        decResult = await Task.Run(() => autoHomeSky.StartAutoHome(AxisId.Axis2, degreeLimit, offSetDec));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }

                SkySettings.Encoders = encoderTemp;
                StopAxes();

                MonitorLog.LogToMonitor(new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Complete: {raResult}|{decResult}"
                });

                if (raResult == AutoHomeResult.Success && decResult == AutoHomeResult.Success)
                {
                    ReSyncAxes(new ParkPosition("AutoHome", SkySettings.AutoHomeAxisX, SkySettings.AutoHomeAxisY), false);
                    Synthesizer.VoicePause = false;
                    Thread.Sleep(1500);
                    Synthesizer.Speak(Application.Current.Resources["btnAutoHomeComplete"].ToString());
                }
                else if (raResult == AutoHomeResult.StopRequested || decResult == AutoHomeResult.StopRequested)
                {
                    // Cancelled by user, do not throw
                }
                else
                {
                    string raMsg = GetAutoHomeResultMessage(raResult, "RA");
                    string decMsg = GetAutoHomeResultMessage(decResult, "Dec");
                    var ex = new Exception($"Incomplete: {raMsg} ({raResult}), {decMsg} ({decResult})");
                    LastAutoHomeError = ex;
                    throw ex;
                }
            }
            catch (Exception ex)
            {
                MonitorLog.LogToMonitor(new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Error,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{ex.Message}|{ex.StackTrace}"
                });
                LastAutoHomeError = ex;
                MountError = ex;
            }
            finally
            {
                AutoHomeProgressBar = 100;
                IsAutoHomeRunning = false;
                Synthesizer.VoicePause = false;
            }
        }

        private static string GetAutoHomeResultMessage(AutoHomeResult result, string axisName)
        {
            switch (result)
            {
                case AutoHomeResult.Success:
                    return $"{axisName} homed successfully";
                case AutoHomeResult.FailedHomeSensorReset:
                    return $"{axisName} failed home sensor reset";
                case AutoHomeResult.HomeSensorNotFound:
                    return $"{axisName} home sensor not found";
                case AutoHomeResult.TooManyRestarts:
                    return $"{axisName} too many restarts";
                case AutoHomeResult.HomeCapabilityCheckFailed:
                    return $"{axisName} home capability check failed";
                case AutoHomeResult.StopRequested:
                    return $"{axisName} auto home stopped";
                default:
                    return $"{axisName} unknown error";
            }
        }
        
        /// <summary>
        /// Makes sure the axes are at full stop
        /// </summary>
        /// <returns></returns>
        private static bool AxesStopValidate()
        {
            if (!IsMountRunning) { return true; }
            Stopwatch stopwatch;
            bool axis2Stopped;
            bool axis1Stopped;
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:

                    stopwatch = Stopwatch.StartNew();
                    while (stopwatch.Elapsed.TotalMilliseconds <= 5000)
                    {
                        SimTasks(MountTaskName.StopAxes);
                        Thread.Sleep(100);
                        var statusX = new CmdAxisStatus(MountQueue.NewId, Axis.Axis1);
                        var axis1Status = (AxisStatus)MountQueue.GetCommandResult(statusX).Result;
                        axis1Stopped = axis1Status.Stopped;

                        var statusY = new CmdAxisStatus(MountQueue.NewId, Axis.Axis2);
                        var axis2Status = (AxisStatus)MountQueue.GetCommandResult(statusY).Result;
                        axis2Stopped = axis2Status.Stopped;

                        if (!axis1Stopped || !axis2Stopped) { continue; }
                        return true;
                    }
                    return false;
                case MountType.SkyWatcher:
                    stopwatch = Stopwatch.StartNew();
                    while (stopwatch.Elapsed.TotalMilliseconds <= 5000)
                    {
                        SkyTasks(MountTaskName.StopAxes);
                        Thread.Sleep(100);
                        var statusX = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis1);
                        axis1Stopped = Convert.ToBoolean(SkyQueue.GetCommandResult(statusX).Result);

                        var statusy = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis2);
                        axis2Stopped = Convert.ToBoolean(SkyQueue.GetCommandResult(statusy).Result);

                        if (!axis1Stopped || !axis2Stopped) { continue; }
                        return true;
                    }
                    return false;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Reports to driver is axis can move
        /// </summary>
        /// <param name="axis"></param>
        /// <returns></returns>
        public static bool CanMoveAxis(TelescopeAxes axis)
        {
            var ax = 0;
            switch (axis)
            {
                case TelescopeAxes.axisPrimary:
                    ax = 1;
                    break;
                case TelescopeAxes.axisSecondary:
                    ax = 2;
                    break;
                case TelescopeAxes.axisTertiary:
                    ax = 3;
                    break;
            }

            return ax != 0 && ax <= SkySettings.NumMoveAxis;
        }

        private static long _positionSequence; // incremented before and after each position update
        private static readonly LimitDebounce MeridianLimitCheck = new LimitDebounce();
        private static readonly LimitDebounce HorizonLimitCheck = new LimitDebounce();

        /// <summary>
        /// True while a slew or axis move is commanded, tracking alone does not count
        /// </summary>
        private static bool IsAxisSlewCommanded()
        {
            if (Math.Abs(RateMovePrimaryAxis) + Math.Abs(RateMoveSecondaryAxis) > 0) { return true; }
            switch (SlewState)
            {
                case SlewType.SlewNone:
                case SlewType.SlewSettle:
                case SlewType.SlewComplete:
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>
        /// AltAz and Polar checks for elevation limits and azimuth slewing limits through flip angle + slew limit
        /// The flip angle is 180 degrees away from the home angle and the slew limit can positive or negative.
        /// GEM mounts check the hour angle limit.
        /// </summary>
        private static void CheckAxisLimits()
        {
            var sequence = Interlocked.Read(ref _positionSequence); // read before any position values

            // Update GEM flip zone flag - axis must be withing flip angle of the meridian (0 or 180 degrees)
            var axisX = SouthernHemisphere ? -_appAxisX : _appAxisX;
            if (SkySettings.AlignmentMode == AlignmentModes.algGermanPolar)
            {
                IsInFlipZone = (-SkySettings.HourAngleLimit <= axisX && axisX <= SkySettings.HourAngleLimit)
                    || (180 - SkySettings.HourAngleLimit <= axisX && axisX <= 180 + SkySettings.HourAngleLimit);
            }
            else
            {
                IsInFlipZone = false;
            }

            if (!SkySettings.LimitsOn) // if user shut off the Limits just return
            {
                LimitAlarm = false;
                MeridianLimitCheck.Reset();
                HorizonLimitCheck.Reset();
                return;
            }

            var limitHitX = false;
            var limitHitY = false;
            var limitHit = false;
            var meridianLimit = false;
            var horizonLimit = false;
            //var msg = string.Empty;
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Debug,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = string.Empty
            };

            //Meridian Limit Test,  combine flip angle and tracking limit for a total limit passed meridian
            var totLimit = SkySettings.HourAngleLimit + SkySettings.AxisTrackingLimit;

            // Check the ranges of the axes primary axis must be in the range plus/minus Flip Angle for AltAz or Polar
            // and -hourAngleLimit to 180 + hourAngleLimit for german polar
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    // Slew limit < 180 there are unreachable positions around the meridian, 
                    // eg +205 degrees and -155 degrees, are unreachable for a slew angle limit of 150 degrees
                    limitHitX = LimitStatus.AtLowerLimitAxisX || LimitStatus.AtUpperLimitAxisX;
                    // The secondary (Alt / Dec) axis must be in the range LowerLimitAxisY to UpperLimitAxisY
                    limitHitY = LimitStatus.AtLowerLimitAxisY || LimitStatus.AtUpperLimitAxisY;
                    meridianLimit = limitHitY;
                    limitHit = LimitStatus.AtLimit;
                    break;
                case AlignmentModes.algPolar:
                    // Slew limit > 180 the mount can move past the meridian angle, and two equivalent positions, 
                    // eg +205 degrees and -155 degrees, are equivalent for a slew angle limit of 200 degrees
                    limitHitX = LimitStatus.AtLowerLimitAxisX || LimitStatus.AtUpperLimitAxisX;
                    // The secondary (Alt / Dec) axis must be in the range LowerLimitAxisY to UpperLimitAxisY
                    limitHitY = LimitStatus.AtLowerLimitAxisY || LimitStatus.AtUpperLimitAxisY;
                    meridianLimit = limitHitX;
                    limitHit = LimitStatus.AtLimit;
                    break;
                // Check the ranges of the primary axis and -hourAngleLimit to 180 + hourAngleLimit for german polar
                case AlignmentModes.algGermanPolar:
                    // the primary axis needs to be in the range -180 to +180 to correspond with hour angles of -12 to 12.
                    // check if we have hit the hour angle limit 
                    if (SouthernHemisphere)
                    {
                        if (_appAxes.X >= SkySettings.HourAngleLimit ||
                            _appAxes.X <= -SkySettings.HourAngleLimit - 180)
                        {
                            limitHit = true;
                        }

                        // Check tracking limit
                        if (_appAxes.X >= totLimit || _appAxes.X <= -totLimit - 180)
                        {
                            meridianLimit = true;
                        }
                    }
                    else
                    {
                        if (_appAxes.X >= SkySettings.HourAngleLimit + 180 ||
                            _appAxes.X <= -SkySettings.HourAngleLimit)
                        {
                            limitHit = true;
                        }

                        //Check Tracking Limit
                        if (_appAxes.X >= totLimit + 180 || _appAxes.X <= -totLimit)
                        {
                            meridianLimit = true;
                        }
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            // Horizon Limit Test
            if (SkySettings.HzLimitPark || SkySettings.HzLimitTracking) // Skip all if set to do nothing
            {
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    if ((Altitude <= SkySettings.AxisHzTrackingLimit
                         || Altitude <= SkySettings.AxisLowerLimitY
                         || Altitude >= SkySettings.AxisUpperLimitY) && Tracking)
                    {
                        limitHit = true;
                        horizonLimit = true;
                    }
                    break;
                case AlignmentModes.algPolar:
                    if (Altitude <= SkySettings.AxisHzTrackingLimit && Tracking)
                    {
                        limitHit = true;
                        horizonLimit = true;
                    }
                    break;
                case AlignmentModes.algGermanPolar:
                    if (SideOfPier == PierSide.pierEast && Altitude <= SkySettings.AxisHzTrackingLimit && Tracking)
                    {
                        limitHit = true;
                        horizonLimit = true;
                    }

                    break;
                }
            }

            // Set the warning indicator light
            LimitAlarm = limitHit;

            // Stopping and parking need the limit on two position samples in a row so one bad read can't stop tracking.
            // While the mount is being slewed one sample is enough, waiting would let it travel further past the limit.
            var slewing = IsAxisSlewCommanded();
            var stable = (sequence & 1) == 0 && Interlocked.Read(ref _positionSequence) == sequence;
            if (stable || slewing)
            {
                meridianLimit = MeridianLimitCheck.Confirm(meridianLimit, sequence / 2, slewing);
                horizonLimit = HorizonLimitCheck.Confirm(horizonLimit, sequence / 2, slewing);
            }
            else
            {
                // positions changed while being checked, the next call decides
                meridianLimit = false;
                horizonLimit = false;
            }

            // Meridian Triggers
            if (meridianLimit)
            {
                monitorItem.Message =
                    $"Meridian Limit Alarm: Park: {SkySettings.LimitPark} | Position: {SkySettings.ParkLimitName} | Stop Tracking: {SkySettings.LimitTracking}";
                MonitorLog.LogToMonitor(monitorItem);

                if (Tracking && SkySettings.LimitTracking)
                {
                    Tracking = false;
                } // turn off tracking

                if (SkySettings.LimitPark && SlewState != SlewType.SlewPark) // only hit this once while in limit
                {
                    var found = SkySettings.ParkPositions.FirstOrDefault(x => x.Name == SkySettings.ParkLimitName);
                    if (found == null)
                    {
                        StopAxes();
                    }
                    else
                    {
                        ParkSelected = found;
                        GoToPark();
                    }
                }
            }
            // Horizon Triggers
            if (horizonLimit)
            {
                monitorItem.Message =
                    $"Horizon Limit Alarm: Park: {SkySettings.HzLimitPark} | Position:{SkySettings.ParkHzLimitName} | Stop Tracking:{SkySettings.HzLimitTracking}";
                MonitorLog.LogToMonitor(monitorItem);

                if (Tracking && SkySettings.HzLimitTracking)
                {
                    Tracking = false;
                } // turn off tracking

                if (SkySettings.HzLimitPark && SlewState != SlewType.SlewPark) // only hit this once while in limit
                {
                    var found = SkySettings.ParkPositions.FirstOrDefault(x => x.Name == SkySettings.ParkHzLimitName);
                    if (found == null)
                    {
                        StopAxes();
                    }
                    else
                    {
                        ParkSelected = found;
                        GoToPark();
                    }
                }
            } 
        }

        /// <summary>
        /// Slew state based on axis status
        /// </summary>
        private static void CheckSlewState()
        {
            var slewing = false;
            switch (SlewState)
            {
                case SlewType.SlewNone:
                    slewing = false;
                    break;
                case SlewType.SlewSettle:
                    slewing = true;
                    break;
                case SlewType.SlewMoveAxis:
                    slewing = true;
                    break;
                case SlewType.SlewRaDec:
                    slewing = true;
                    break;
                case SlewType.SlewAltAz:
                    slewing = true;
                    break;
                case SlewType.SlewPark:
                    slewing = true;
                    // Tracking = false;  // Tracking reject already false issue
                    // AtPark = true;
                    break;
                case SlewType.SlewHome:
                    slewing = true;
                    //  Tracking = false; // Tracking reject already false issue
                    break;
                case SlewType.SlewHandpad:
                    slewing = true;
                    break;
                case SlewType.SlewComplete:
                    SlewState = SlewType.SlewNone;
                    break;
                default:
                    SlewState = SlewType.SlewNone;
                    break;
            }

            if ((Math.Abs(RateMovePrimaryAxis) + Math.Abs(RateMoveSecondaryAxis)) > 0) { slewing = true; }
            IsSlewing = slewing;
        }

        /// <summary>
        /// Resets the spiral list if slew is out of limit
        /// </summary>
        private static void CheckSpiralLimit()
        {
            if (!SkySettings.SpiralLimits) return;
            if (SpiralCollection.Count == 0) return;
            var point = SpiralCollection[0];
            if (point == null) return;
            // calc distance between two coordinates
            var distance = Calculations.AngularDistance(RightAscensionXForm, DeclinationXForm, point.RaDec.X, point.RaDec.Y);
            if (distance <= SkySettings.SpiralDistance) return;
            SpiralCollection.Clear();
            SkySettings.SpiralDistance = 0;
            SpiralChanged = true;
        }

        ///// <summary>
        ///// Convert the move rate in hour angle and declination to a move rate in altitude and azimuth
        ///// </summary>
        ///// <param name="haRate">The ha rate.</param>
        ///// <param name="decRate">The dec rate </param>
        ///// <returns></returns>
        //private static Vector ConvertRateToAltAz(double haRate, double decRate)
        //{
        //    return ConvertRateToAltAz(haRate, decRate, TargetDec);
        //}

        /// <summary>
        /// Convert the move rate in hour angle and declination to a move rate in altitude and azimuth
        /// </summary>
        /// <param name="haRate">The ha rate.</param>
        /// <param name="decRate">The dec rate </param>
        /// <param name="targetDec"></param>
        /// <returns></returns>
        private static Vector ConvertRateToAltAz(double haRate, double decRate, double targetDec)
        {
            var change = new Vector(0,0);
            if (double.IsNaN(targetDec)) { return change; }

            var azimuthRate = new Vector(); // [X,Y] = [ha, dec]
            var altitudeRate = new Vector(); // [X,Y] = [ha, dec]

            var latRad = Principles.Units.Deg2Rad(SkySettings.Latitude);
            var azmRad = Principles.Units.Deg2Rad(Azimuth);
            var haRad = Principles.Units.Hrs2Rad(Lha);
            var decRad = Principles.Units.Deg2Rad(targetDec);
            var zenithAngle = Principles.Units.Deg2Rad((90 - Altitude)); // in radians

            // get the azimuth and altitude geometry factors for changing ha
            altitudeRate.X = Sin(azmRad) * Cos(latRad);
            // fails at zenith so set a very large value, the limit check will trap this
            azimuthRate.X =
                Abs(Altitude - 90.0) > 0
                    ? (Sin(latRad) -
                       Cos(latRad) * Cos(azmRad) / Tan(zenithAngle))
                    :
                    //Abs(Altitude - 90.0) > 0
                    //    ? (Sin(latRad) * Sin(zenithAngle) -
                    //       Cos(latRad) * Cos(zenithAngle) * Cos(azmRad)) / Sin(zenithAngle)
                    //_altAzm.Y != 90.0 ?(Math.Sin(latRad) * Math.Sin(zenithAngle) - Math.Cos(latRad) * Math.Cos(zenithAngle) * Math.Cos(azmRad)) / Math.Sin(zenithAngle) :
                    Azimuth >= 90 && Azimuth <= 270
                        ? 10000
                        : -10000;

            // get the azimuth and altitude geometry factors for changing dec
            // fails at zenith so set a very large value, the limit check will trap this
            altitudeRate.Y =
                Abs(Altitude - 90.0) > 0
                ? (Sin(decRad) * Sin(latRad) -
                   Sin(decRad) * Cos(haRad) * Cos(latRad)) / Sin(zenithAngle)
                :
                Azimuth >= 90 && Azimuth <= 270
                    ? 10000
                    : -10000;
            // fails at zenith so set a very large value, the limit check will trap this
            azimuthRate.Y =
                Abs(Altitude - 90.0) > 0
                ? (Sin(zenithAngle) * Sin(haRad) * Cos(decRad) +
                   Sin(decRad) * Cos(haRad) * Cos(latRad) -
                   Cos(decRad) * Sin(latRad)) /
                  ((Sin(decRad) * Cos(latRad) -
                   Cos(decRad) * Cos(haRad) * Sin(latRad)) * Sin(zenithAngle))
                :
                Azimuth >= 90 && Azimuth <= 270
                    ? 10000
                    : -10000;

            // calculate the rate of change in altitude and azimuth using the hour angle and dec change rate and geometry factors.
            change.Y = altitudeRate.X * haRate + altitudeRate.Y * decRate;
            change.X = azimuthRate.X * haRate + azimuthRate.Y * decRate;
            // stop the secondary going past the vertical
            if (change.Y > 90 - Altitude) { change.Y = 0; }
            // limit the primary to the maximum slew rate
            if (change.X < -SlewSpeedEight) { change.X = -SlewSpeedEight; }
            if (change.X > SlewSpeedEight) { change.X = SlewSpeedEight; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Data,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"change:{change.X}|{change.Y}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            return change;
        }

        /// <summary>
        /// Cycles tracking
        /// </summary>
        /// <param name="silence">turns off voice</param>
        /// <remarks>planetarium programs fix which doesn't turn on tracking before a goto</remarks>
        public static void CycleOnTracking(bool silence)
        {
            if (silence) { TrackingSpeak = false; }

            // Tracking = false;
            Tracking = true;

            if (silence) { TrackingSpeak = true; }
        }

        /// <summary>
        /// Event handler for timed update AltAz tracking
        /// </summary>
        private static void AltAzTrackingTimerEvent(object sender, EventArgs e)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MonitorLog.GetCurrentMethod(),
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"TimerID|{_altAzTrackingTimer?.TimerID}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            if (ShouldApplySkyWatcherResumeRecovery && IsResumeRecoveryInProgress)
            {
                var gatedMonitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = "Skipped during resume recovery"
                };
                MonitorLog.LogToMonitor(gatedMonitorItem);
                return;
            }

            // timer must be running to update tracking
            if (_altAzTrackingTimer?.IsRunning == true)
            {
                // handle timer race condition triggering handler
                if (Interlocked.CompareExchange(ref _altAzTrackingLock, -1, 0) == 0)
                {
                    SetTracking();
                    // Release the lock
                    _altAzTrackingLock = 0;
                }
            }
        }

        /// <summary>
        /// Stop Alt Az tracking timer
        /// </summary>
        private static void StopAltAzTrackingTimer()
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MonitorLog.GetCurrentMethod(),
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"TimerID|{_altAzTrackingTimer?.TimerID}|Running|{_altAzTrackingTimer?.IsRunning}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            if (_altAzTrackingTimer != null)
            {
                _altAzTrackingTimer.Tick -= AltAzTrackingTimerEvent;
                if (_altAzTrackingTimer.IsRunning)
                {
                    _altAzTrackingTimer.Stop();
                }
                _altAzTrackingTimer.Dispose();
                _altAzTrackingTimer = null;
            }
        }

        /// <summary>
        /// Start Alt Az tracking timer
        /// </summary>
        private static void StartAltAzTrackingTimer()
        {
            var timerId = _altAzTrackingTimer?.TimerID;
            _altAzTrackingTimer = new MediaTimer
            {
                Period = SkySettings.AltAzTrackingUpdateInterval
            };
            _altAzTrackingTimer.Tick += AltAzTrackingTimerEvent;
            _altAzTrackingTimer.Start();
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MonitorLog.GetCurrentMethod(),
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"TimerID on entry|{timerId}|TimerID|{_altAzTrackingTimer?.TimerID}|Running|{_altAzTrackingTimer?.IsRunning}"
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        /// <summary>
        /// Alt Az timer is running property
        /// </summary>
        private static bool AltAzTimerIsRunning => _altAzTrackingTimer?.IsRunning == true;

        //private static double[] _lastAltAzTarget = new[] { double.NaN, double.NaN, };

        /// <summary>
        /// Update AltAz tracking rates including delta for tracking error
        /// </summary>
        private static void SetAltAzTrackingRates(AltAzTrackingType altAzTrackingType)
        {
            switch (altAzTrackingType)
            {
                case AltAzTrackingType.Predictor:
                    double[] delta = { 0.0, 0.0 };
                    if (SkyPredictor.RaDecSet)
                    {
                        // Update mount position
                        MountPositionUpdated = false;
                        UpdateSteps();
                        while (!MountPositionUpdated) Thread.Sleep(10);
                        var steps = Steps;
                        DateTime nextTime = HiResDateTime.UtcNow.AddMilliseconds(SkySettings.AltAzTrackingUpdateInterval);
                        var raDec = SkyPredictor.GetRaDecAtTime(nextTime);
                        // get required target position in topo coordinates
                        var internalRaDec = Transforms.CoordTypeToInternal(raDec[0], raDec[1]);
                        var skyTarget = Coordinate.RaDec2AltAz(internalRaDec.X, internalRaDec.Y, GetLocalSiderealTime(nextTime), SkySettings.Latitude);
                        Array.Reverse(skyTarget);
                        skyTarget = GetSyncedAxes(skyTarget);
                        var rawPositions = new[] { ConvertStepsToDegrees(steps[0], 0), ConvertStepsToDegrees(steps[1], 1) };
                        delta[0] = Range.Range180((skyTarget[0] - rawPositions[0]));
                        delta[1] = Range.Range180((skyTarget[1] - rawPositions[1]));
                        const double milliSecond = 0.001;
                        _skyTrackingRate.X = delta[0] / (SkySettings.AltAzTrackingUpdateInterval * milliSecond);
                        _skyTrackingRate.Y = delta[1] / (SkySettings.AltAzTrackingUpdateInterval * milliSecond);
                        var monitorItem = new MonitorEntry
                        {
                            Datetime = HiResDateTime.UtcNow,
                            Device = MonitorDevice.Server,
                            Category = MonitorCategory.Server,
                        Type = MonitorType.Data,
                            Method = MethodBase.GetCurrentMethod()?.Name,
                            Thread = Thread.CurrentThread.ManagedThreadId,
                            Message = $"Ra:{internalRaDec.X}|Dec:{internalRaDec.Y}|Azimuth delta:{delta[0]}|Altitude delta:{delta[1]}"
                        };
                        MonitorLog.LogToMonitor(monitorItem);
                    }
                    break;
                case AltAzTrackingType.Rate:
                    _skyTrackingRate = ConvertRateToAltAz(CurrentTrackingRate(), 0.0, DeclinationXForm);
                    break;
            }
        }

        /// <summary>
        /// Cancel all currently executing async operations
        /// </summary>
        public static void CancelAllAsync()
        {
            if (_ctsGoTo != null || _ctsPulseGuideDec != null || _ctsPulseGuideRa != null || _ctsHcPulseGuide != null)
            {
                lock (GoToCancellationLock) { _ctsGoTo?.Cancel(); }
                _ctsPulseGuideDec?.Cancel();
                _ctsPulseGuideRa?.Cancel();
                _ctsHcPulseGuide?.Cancel();
                var sw = Stopwatch.StartNew();
                while (_ctsGoTo != null &&_ctsPulseGuideDec != null && _ctsPulseGuideRa != null && _ctsHcPulseGuide != null && sw.ElapsedMilliseconds< 2000)
                    Thread.Sleep(200); // wait for any pending pulse guide operations to wake up and cancel
            }
        }

        /// <summary>
/// Calculates the current RA tracking rate used in arc seconds per second
/// </summary>
/// <returns></returns>
        public static double CurrentTrackingRate()
        {
            double rate;
            switch (SkySettings.TrackingRate)
            {
                case DriveRates.driveSidereal:
                    rate = SkySettings.SiderealRate;
                    break;
                case DriveRates.driveSolar:
                    rate = SkySettings.SolarRate;
                    break;
                case DriveRates.driveLunar:
                    rate = SkySettings.LunarRate;
                    break;
                case DriveRates.driveKing:
                    rate = SkySettings.KingRate;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (rate < SiderealRate * 2 & rate != 0) //add any custom gearing offset
            {
                rate += TrackingOffsetRaRate;
            }

            //Implement Pec
            if (PecOn && Tracking && PecBinNow != null && !double.IsNaN(PecBinNow.Item2))
            {
                // safety check to make sure factor isn't too big
                if (Math.Abs(PecBinNow.Item2 - 1) < .04)
                {
                    rate *= PecBinNow.Item2;
                }
            }
            rate /= 3600;
            if (SkySettings.RaTrackingOffset <= 0) { return rate; }
            var offsetRate = rate * (Convert.ToDouble(SkySettings.RaTrackingOffset) / 100000);
            rate += offsetRate;
            return rate;
        }

        /// <summary>
        /// Determine which SideOfPier for a given Ra/Dec coordinate
        /// </summary>
        /// <remarks>Ra/Dec must already be converted using Transforms.CordTypeToInternal.</remarks>
        /// <remarks>Checks if a flip it required for coordinates</remarks>
        /// <param name="rightAscension"></param>
        /// <param name="declination"></param>
        /// <returns></returns>
        public static PierSide DetermineSideOfPier(double rightAscension, double declination)
        {
            var sop = SideOfPier;
            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
            {
                return PierSide.pierUnknown;
            }

            if (SkySettings.AlignmentMode == AlignmentModes.algGermanPolar)
            {
                var savedFlip = FlipOnNextGoto;   // don't consume a pending forced flip
                var axes = Axes.RaDecToAxesXy(new[] { rightAscension, declination });
                FlipOnNextGoto = savedFlip;
                return SideOfPierFromAppY(Axes.AxesMountToApp(axes)[1]);
            }

            var flipReq = Axes.IsFlipRequired(new[] { rightAscension, declination });

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Ra:{rightAscension}|Dec:{declination}|Flip:{flipReq}|SoP:{sop}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            switch (sop)
            {
                case PierSide.pierEast:
                    return flipReq ? PierSide.pierWest : PierSide.pierEast;
                case PierSide.pierWest:
                    return flipReq ? PierSide.pierEast : PierSide.pierWest;
                case PierSide.pierUnknown:
                    return PierSide.pierUnknown;
                default:
                    return PierSide.pierUnknown;
            }
        }

        /// <summary>
        /// Evaluate and return slew motion state used by AltAz
        /// Equals condition determines default slew motion when at home position
        /// </summary>
        /// <returns></returns>
        private static PierSide GetAzDirection()
        {
            var azDirection = _actualAxisX >= 0.0 ? PierSide.pierEast : PierSide.pierWest;
            if (AtHome) azDirection = PierSide.pierEast;
            return azDirection;
        }

        /// <summary>
        /// Set mechanical direction for dec rate
        /// Positive direction mean go mechanical north
        /// </summary>
        /// <returns></returns>
        private static double GetDecRateDirection(double rate)
        {
            bool moveNorth = rate > 0;
            bool isEast = SideOfPier == PierSide.pierEast;
            bool isWest = SideOfPier == PierSide.pierWest;
            bool invert = false;
            rate = Math.Abs(rate);

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                case MountType.SkyWatcher:
                    switch (SkySettings.AlignmentMode)
                    {
                        case AlignmentModes.algAltAz:
                            // No direction change needed for AltAz
                            break;

                        case AlignmentModes.algPolar:
                            if (isEast || isWest)
                            {
                                if (SkySettings.Mount == MountType.Simulator)
                                {
                                    if (SouthernHemisphere)
                                        invert = (isEast && moveNorth) || (isWest && !moveNorth);
                                    else
                                        invert = (isEast && !moveNorth) || (isWest && moveNorth);
                                }
                                else // SkyWatcher
                                {
                                    if (SouthernHemisphere)
                                        invert = (isEast && moveNorth) || (isWest && !moveNorth);
                                    else
                                        invert = (isEast && !moveNorth) || (isWest && moveNorth);
                                    if (PolarMode == PolarMode.Left) invert = !invert;
                                }
                            }
                            break;
                        case AlignmentModes.algGermanPolar:
                            if (isEast || isWest)
                            {
                                if (SkySettings.Mount == MountType.Simulator)
                                {
                                    if (SouthernHemisphere)
                                        invert = (isEast && moveNorth) || (isWest && !moveNorth);
                                    else
                                        invert = (isEast && !moveNorth) || (isWest && moveNorth);
                                }
                                else // SkyWatcher
                                {
                                    if (SouthernHemisphere)
                                        invert = (isEast && moveNorth) || (isWest && !moveNorth);
                                    else
                                        invert = (isEast && moveNorth) || (isWest && !moveNorth);
                                }
                            }
                            break;
                    }
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (invert) rate = -rate;
            return rate;
        }
        /// <summary>
        /// Set mechanical direction for ra rate
        /// Positive direction mean go mechanical east
        /// </summary>
        /// <returns></returns>
        private static double GetRaRateDirection(double rate)
        {
            var east = rate > 0;
            rate = Math.Abs(rate);

            if (SouthernHemisphere)
            {
                if (!east) { rate = -rate; }
            }
            else
            {
                if (east) { rate = -rate; }
            }

            return rate;
        }

        public static ParkPosition GetStoredParkPosition()
        {
            var p = new ParkPosition { Name = SkySettings.ParkName, X = SkySettings.ParkAxes[0], Y = SkySettings.ParkAxes[1] };
            return p;
        }

        /// <summary>
        /// Used when the mount is first turned on and the instance is created
        /// </summary>
        private static double[] GetDefaultPositions()
        {
            // set default home position or get home override from the settings 
            double[] positions; // positions = new double[]{0, 0};
            string name = String.Empty;
            // home axes are mount values - computed lazily via HomeAxes property
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Home position,{name}|{HomeAxes.X}|{HomeAxes.Y}|{SkySettings.HomeAxisX}|{SkySettings.HomeAxisY}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            if (AtPark)
            {
                if (SkySettings.AutoTrack)
                {
                    AtPark = false;
                    Tracking = SkySettings.AutoTrack;
                }
                positions = Axes.AxesAppToMount(SkySettings.ParkAxes);
                ParkSelected = GetStoredParkPosition();

                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Parked,{SkySettings.ParkName}|{SkySettings.ParkAxes[0]}|{SkySettings.ParkAxes[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);

            }
            else
            {
                positions = new[] { HomeAxes.X, HomeAxes.Y };
            }

            monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"Load:{positions[0]}|{positions[1]}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            return positions;
        }

        /// <summary>
        /// Gets current converted positions from the mount in degrees
        /// </summary>
        /// <returns></returns>
        private static double[] GetRawDegrees()
        {
            var actualDegrees = new[] { double.NaN, double.NaN };
            if (!IsMountRunning) { return actualDegrees; }
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    var simPositions = new CmdAxesDegrees(MountQueue.NewId);
                    actualDegrees = (double[])MountQueue.GetCommandResult(simPositions).Result;
                    break;
                case MountType.SkyWatcher:
                    var skyPositions = new SkyGetPositionsInDegrees(SkyQueue.NewId);
                    actualDegrees = (double[])SkyQueue.GetCommandResult(skyPositions).Result;
                    return CheckSkyErrors(skyPositions) ? null : actualDegrees;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            return actualDegrees;
        }

        /// <summary>
        /// Convert steps to degrees
        /// </summary>
        /// <param name="steps"></param>
        /// <param name="axis"></param>
        /// <returns>degrees</returns>
        private static double ConvertStepsToDegrees(double steps, int axis)
        {
            double degrees;
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    degrees = steps / FactorStep[axis];
                    break;
                case MountType.SkyWatcher:
                    degrees = Principles.Units.Rad2Deg1(steps * FactorStep[axis]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            return degrees;
        }

        /// <summary>
        /// Get steps from the mount
        /// </summary>
        /// <returns>double array</returns>
        private static double[] GetRawSteps()
        {
            var steps = new[] { double.NaN, double.NaN };
            if (!IsMountRunning) { return steps; }
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    var simPositions = new CmdAxesDegrees(MountQueue.NewId);
                    steps = (double[])MountQueue.GetCommandResult(simPositions).Result;
                    steps[0] *= FactorStep[0];
                    steps[1] *= FactorStep[1];
                    break;
                case MountType.SkyWatcher:
                    var skySteps = new SkyGetSteps(SkyQueue.NewId);
                    steps = (double[])SkyQueue.GetCommandResult(skySteps).Result;

                    return CheckSkyErrors(skySteps) ? new[] { double.NaN, double.NaN } : steps;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            return steps;
        }

        private static DateTime _lastUpdateStepsTime = DateTime.MinValue;
        private static readonly object LastUpdateLock = new object();

        /// <summary>
        /// Main get for the Steps
        /// </summary>
        /// <returns></returns>
        public static void UpdateSteps()
        {
            lock (LastUpdateLock)
            {
                if (IsMountRunning || (_lastUpdateStepsTime.AddMilliseconds(100) < HiResDateTime.UtcNow))
                {
                    switch (SkySettings.Mount)
                    {
                        case MountType.Simulator:
                            _ = new CmdAxesSteps(MountQueue.NewId);
                            break;
                        case MountType.SkyWatcher:
                            _ = new SkyUpdateSteps(SkyQueue.NewId);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    _lastUpdateStepsTime = HiResDateTime.UtcNow;
                }
            }
        }

        /// <summary>
        /// Gets current positions from the mount in steps
        /// </summary>
        /// <returns></returns>
        private static double? GetRawSteps(int axis)
        {
            if (!IsMountRunning) { return null; }
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    var simPositions = new CmdAxisSteps(MountQueue.NewId);
                    var a = (int[])MountQueue.GetCommandResult(simPositions).Result;

                    switch (axis)
                    {
                        case 0:
                            return Convert.ToDouble(a[0]);
                        case 1:
                            return Convert.ToDouble(a[1]);
                        default:
                            return null;
                    }
                case MountType.SkyWatcher:
                    switch (axis)
                    {
                        case 0:
                            var b = new SkyGetAxisPositionCounter(SkyQueue.NewId, AxisId.Axis1);
                            return Convert.ToDouble(SkyQueue.GetCommandResult(b).Result);
                        case 1:
                            var c = new SkyGetAxisPositionCounter(SkyQueue.NewId, AxisId.Axis2);
                            return Convert.ToDouble(SkyQueue.GetCommandResult(c).Result);
                        default:
                            return null;
                    }
                default:
                    return null;
            }
        }

        public static Tuple<double?, DateTime> GetRawStepsDt(int axis)
        {
            if (!IsMountRunning) { return null; }
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    switch (axis)
                    {
                        case 0:
                            var a = new AxisStepsDt(MountQueue.NewId, Axis.Axis1);
                            return MountQueue.GetCommandResult(a).Result;
                        case 1:
                            var b = new AxisStepsDt(MountQueue.NewId, Axis.Axis2);
                            return MountQueue.GetCommandResult(b).Result;
                        default:
                            return null;
                    }
                case MountType.SkyWatcher:
                    switch (axis)
                    {
                        case 0:
                            var b = new SkyGetAxisPositionDate(SkyQueue.NewId, AxisId.Axis1);
                            return SkyQueue.GetCommandResult(b).Result;
                        case 1:
                            var c = new SkyGetAxisPositionCounter(SkyQueue.NewId, AxisId.Axis2);
                            return SkyQueue.GetCommandResult(c).Result;
                        default:
                            return null;
                    }
                default:
                    return null;
            }
        }

        ///// <summary>
        ///// gets HC speed in degrees
        ///// </summary>
        ///// <param name="speed"></param>
        ///// <returns></returns>
        //public static double GetSlewSpeed(SlewSpeed speed)
        //{
        //    switch (speed)
        //    {
        //        case SlewSpeed.One:
        //            return SlewSpeedOne;
        //        case SlewSpeed.Two:
        //            return SlewSpeedTwo;
        //        case SlewSpeed.Three:
        //            return SlewSpeedThree;
        //        case SlewSpeed.Four:
        //            return SlewSpeedFour;
        //        case SlewSpeed.Five:
        //            return SlewSpeedFive;
        //        case SlewSpeed.Six:
        //            return SlewSpeedSix;
        //        case SlewSpeed.Seven:
        //            return SlewSpeedSeven;
        //        case SlewSpeed.Eight:
        //            return SlewSpeedEight;
        //        default:
        //            return 0.0;
        //    }
        //}

        /// <summary>
        /// Initiates an asynchronous GoTo operation to move the mount to the specified target coordinates.
        /// </summary>
        /// <remarks>This method handles various mount states, including stopping any ongoing slewing
        /// operations, canceling pending asynchronous operations, and ensuring the mount is ready for the new GoTo
        /// command. <para> The method supports different mount types and slewing modes, such as equatorial (RA/Dec) and
        /// alt-azimuth slewing. It also manages tracking states and updates the mount's internal state based on the
        /// operation's outcome. </para> <para> If the mount is not running, the method exits early and signals the
        /// <paramref name="goToStarted"/> handle. If the operation is canceled or fails, the mount's axes are stopped,
        /// and the internal state is reset. </para></remarks>
        /// <param name="target">An array of two doubles representing the target coordinates.</param>
        /// <param name="slewState">The type of slew operation to perform, specified as a <see cref="SlewType"/>.</param>
        /// <param name="goToStarted">An <see cref="EventWaitHandle"/> that is signaled when the GoTo operation starts.</param>
        /// <param name="tracking">Optional. A boolean value indicating whether tracking should be enabled after the GoTo operation completes.
        /// Defaults to <see langword="false"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if an unsupported mount type or slew type is specified.</exception>
        private static void GoToAsync(double[] target, SlewType slewState, EventWaitHandle goToStarted, bool tracking = false)
        {
            MonitorEntry monitorItem;
            if (!IsMountRunning)
            {
                goToStarted.Set();
                return;
            }

            CancelAllAsync();
            while (_ctsGoTo != null) Thread.Sleep(10);
            if (IsSlewing)
            {
                SlewState = SlewType.SlewNone;
                var stopped = AxesStopValidate();
                if (!stopped)
                {
                    AbortSlew(true);
                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Warning,
                        Method = MonitorLog.GetCurrentMethod(),
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = "Timeout stopping axes"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    return;
                }
            }

            SlewState = slewState;
            var startingState = slewState;
            // Planetarium fix to set Tracking for non-AsCom compliant programs - set true by GoToCoordinatesAsync()
            var trackingState = tracking || Tracking;
            TrackingSpeak = false;
            Tracking = false;
            if (slewState == SlewType.SlewRaDec)
            {
                SkyPredictor.Set(TargetRa, TargetDec, RateRa, RateDec); // 
            }
            // Assume fail
            try
            {
                lock (GoToCancellationLock) { _ctsGoTo = new CancellationTokenSource(); }
                IsSlewing = true;
                goToStarted.Set(); // Signal that GoTo has started so async AsCom operations can return with Slewing = true
                var returnCode = 1;
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        returnCode = SimGoTo(target, trackingState, slewState, _ctsGoTo.Token);
                        break;
                    case MountType.SkyWatcher:
                        returnCode = SkyGoTo(target, trackingState, slewState, _ctsGoTo.Token);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();

                }

                TrackingSpeak = false;

                if (returnCode == 0)
                {
                    if (SlewState == SlewType.SlewNone)
                    {
                        if (!_abortSlewInProgress) Tracking = trackingState;
                        TrackingSpeak = true;
                        return;
                    }

                    switch (startingState)
                    {
                        case SlewType.SlewNone:
                        case SlewType.SlewSettle:
                        case SlewType.SlewMoveAxis:
                            break;
                        case SlewType.SlewRaDec:
                            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                            {
                                // update TargetRa and TargetDec after slewing with offset rates as per AsCom spec
                                if (SkyPredictor.RatesSet)
                                {
                                    var targetRaDec = SkyPredictor.GetRaDecAtTime(HiResDateTime.UtcNow);
                                    TargetRa = targetRaDec[0];
                                    TargetDec = targetRaDec[1];
                                }

                                // use tracking to complete slew for Alt Az mounts
                                SkyPredictor.Set(TargetRa, TargetDec);
                                _tracking = true;
                                _trackingMode = TrackingMode.AltAz;
                                SetTracking();
                                var sw = Stopwatch.StartNew();
                                // wait before completing async slew, double time for low resolution mounts 
                                var highResMount = Conversions.StepPerArcSec(Math.Min(StepsPerRevolution[0], StepsPerRevolution[1])) > 5;
                                var waitTime = highResMount ? 2 * SkySettings.AltAzTrackingUpdateInterval : 4 * SkySettings.AltAzTrackingUpdateInterval;
                                while (sw.ElapsedMilliseconds < waitTime)
                                {
                                    if (_ctsGoTo?.IsCancellationRequested == true)
                                    {
                                        // Stop current Alt Az tracking timed action
                                        StopAltAzTrackingTimer();
                                        // Prevent re-enabling by this thread
                                        trackingState = false;
                                        // Stop tracking motion 
                                        StopAxes();
                                        break;
                                    }
                                    else
                                        Thread.Sleep(100);
                                }
                            }

                            break;
                        case SlewType.SlewAltAz:
                            break;
                        case SlewType.SlewPark:
                            trackingState = false;
                            AtPark = true;
                            SkyPredictor.Reset();
                            break;
                        case SlewType.SlewHome:
                            trackingState = false;
                            SkyPredictor.Reset();
                            break;
                        case SlewType.SlewHandpad:
                            // ensure tracking if enabled has the correct target
                            SkyPredictor.Set(RightAscensionXForm, DeclinationXForm);
                            break;
                        case SlewType.SlewComplete:
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Information,
                        Method = MonitorLog.GetCurrentMethod(),
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message =
                            $"{SlewState} finished|code|{returnCode}|{Util.HoursToHMS(RightAscensionXForm, "h ", ":", "", 2)}|{Util.DegreesToDMS(DeclinationXForm, " ", ":", "", 2)}|Actual|{ActualAxisX}|{ActualAxisY}"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    if (!_abortSlewInProgress) Tracking = trackingState;
                    if (Tracking) Thread.Sleep(1500);
                    SlewState = SlewType.SlewNone;
                    IsSop = false;
                    SpeakSlewEnd(startingState);
                    TrackingSpeak = true;
                }
                else
                {
                    // Handle can't slew    
                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Warning,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = "GoTo coordinates outside axes limits"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    SlewState = SlewType.SlewNone;
                    SpeakSlewEnd(startingState);
                    Tracking = false;
                    TrackingSpeak = true;
                    IsSop = false;
                }
            }
            catch (Exception ex)
            {
                // OperationCanceledException thrown by SimGoTo or SkyGoTo
                // AggregateException with base OperationCanceledException thrown by PrecisionGoTo
                var cancelled = ex is OperationCanceledException || ex.GetBaseException() is OperationCanceledException;
                if (!cancelled) { SlewFault = ex; }
                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = cancelled ? "GoTo cancelled by command" : "GoTo failed, axes stopped"
                };
                MonitorLog.LogToMonitor(monitorItem);
                // Reset rates and axis movement
                _rateMoveAxes = new Vector(0, 0);
                MoveAxisActive = false;
                _rateRaDec = new Vector(0, 0);
                // Stop axes
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        SimTasks(MountTaskName.StopAxes);
                        break;
                    case MountType.SkyWatcher:
                        SkyTasks(MountTaskName.StopAxes);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }

                SlewState = SlewType.SlewNone;
                IsSop = false;
                if (!_abortSlewInProgress) Tracking = trackingState;
                // Some unknown exception
                if (!cancelled)
                    MountError = new Exception($"GoTo Async Error|{ex.Message}");
            }
            finally
            {
                lock (GoToCancellationLock)
                {
                    _ctsGoTo?.Dispose();
                    _ctsGoTo = null;
                }
            }
        }

        /// <summary>
        /// Goto home slew
        /// </summary>
        public static void GoToHome()
        {
            if (AtHome || SlewState == SlewType.SlewHome) return;

            Tracking = false;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = "Slew to Home"
            };
            MonitorLog.LogToMonitor(monitorItem);
            SlewMount(HomeAxes, SlewType.SlewHome);
        }

        /// <summary>
        /// Goto park slew
        /// </summary>
        public static void GoToPark()
        {
            Tracking = false;


            // get position selected could be set from UI or AsCom
            var ps = ParkSelected; // get position selected could be set from UI or AsCom
            if (ps == null) { return; }
            if (double.IsNaN(ps.X)) { return; }
            if (double.IsNaN(ps.Y)) { return; }
            SetParkAxis(ps.Name, ps.X, ps.Y);

            // Store for startup default position
            SkySettings.ParkAxes = new[] { ps.X, ps.Y };
            SkySettings.ParkName = ps.Name;

            Tracking = false;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{ps.Name}|{ps.X}|{ps.Y}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            SlewMount(new Vector(ps.X, ps.Y), SlewType.SlewPark);
        }

        /// <summary>
        /// return the change in axis values as a result of any HC button presses
        /// </summary>
        /// <returns></returns>
        public static void HcMoves(SlewSpeed speed, SlewDirection direction, HcMode hcMode, bool hcAntiRa, bool hcAntiDec, int raBacklash, int decBacklash)
        {
            if (!IsMountRunning) { return; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{SkySettings.HcSpeed}|{hcMode}|{direction}|{ActualAxisX}|{ActualAxisY}"
            };
            MonitorLog.LogToMonitor(monitorItem);
            var altAzModeSet = (SkySettings.AlignmentMode == AlignmentModes.algAltAz);

            var change = new double[] { 0, 0 };
            double delta;
            switch (speed)
            {
                case SlewSpeed.One:
                    delta = _slewSpeedOne;
                    break;
                case SlewSpeed.Two:
                    delta = _slewSpeedTwo;
                    break;
                case SlewSpeed.Three:
                    delta = _slewSpeedThree;
                    break;
                case SlewSpeed.Four:
                    delta = _slewSpeedFour;
                    break;
                case SlewSpeed.Five:
                    delta = _slewSpeedFive;
                    break;
                case SlewSpeed.Six:
                    delta = _slewSpeedSix;
                    break;
                case SlewSpeed.Seven:
                    delta = _slewSpeedSeven;
                    break;
                case SlewSpeed.Eight:
                    delta = SlewSpeedEight;
                    break;
                default:
                    delta = 0;
                    break;
            }

            // Check hand control mode and direction
            switch (hcMode)
            {
                case HcMode.Axes:
                    switch (direction)
                    {
                        case SlewDirection.SlewNorth:
                        case SlewDirection.SlewUp:
                            change[1] = delta;
                            break;
                        case SlewDirection.SlewSouth:
                        case SlewDirection.SlewDown:
                            change[1] = -delta;
                            break;
                        case SlewDirection.SlewEast:
                        case SlewDirection.SlewLeft:
                            change[0] = SouthernHemisphere && !altAzModeSet ? -delta : delta;
                            break;
                        case SlewDirection.SlewWest:
                        case SlewDirection.SlewRight:
                            change[0] = SouthernHemisphere && !altAzModeSet ? delta : -delta;
                            break;
                        case SlewDirection.SlewNoneRa:
                            if (_hcPrevMoveRa != null)
                            {
                                _hcPrevMoveRa.StepEnd = GetRawSteps(0);
                                if (_hcPrevMoveRa.StepEnd.HasValue && _hcPrevMoveRa.StepStart.HasValue)
                                {
                                    _hcPrevMoveRa.StepDiff = Math.Abs(_hcPrevMoveRa.StepEnd.Value - _hcPrevMoveRa.StepStart.Value);
                                }
                            }
                            break;
                        case SlewDirection.SlewNoneDec:
                            if (_hcPrevMoveDec != null)
                            {
                                _hcPrevMoveDec.StepEnd = GetRawSteps(1);
                                if (_hcPrevMoveDec.StepEnd.HasValue && _hcPrevMoveDec.StepStart.HasValue)
                                {
                                    _hcPrevMoveDec.StepDiff = Math.Abs(_hcPrevMoveDec.StepEnd.Value - _hcPrevMoveDec.StepStart.Value);
                                    HcPrevMovesDec.Add(_hcPrevMoveDec.StepDiff);
                                }
                            }
                            break;
                        case SlewDirection.SlewNorthEast:
                            change[1] = delta;
                            change[0] = SouthernHemisphere && !altAzModeSet ? -delta : delta;
                            break;
                        case SlewDirection.SlewNorthWest:
                            change[1] = delta;
                            change[0] = SouthernHemisphere && !altAzModeSet ? delta : -delta;
                            break;
                        case SlewDirection.SlewSouthEast:
                            change[1] = -delta;
                            change[0] = SouthernHemisphere && !altAzModeSet ? -delta : delta;
                            break;
                        case SlewDirection.SlewSouthWest:
                            change[1] = -delta;
                            change[0] = SouthernHemisphere && !altAzModeSet ? delta : -delta;
                            break;
                        default:
                            change[0] = 0;
                            change[1] = 0;
                            break;
                    }
                    break;
                case HcMode.Guiding:
                    switch (direction)
                    {
                        case SlewDirection.SlewNorth:
                        case SlewDirection.SlewUp:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierEast ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierEast ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                            }
                            else
                            {
                                change[1] = delta;
                            }
                            break;
                        case SlewDirection.SlewSouth:
                        case SlewDirection.SlewDown:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierWest ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierWest ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                            }
                            else
                            {
                                change[1] = -delta;
                            }
                            break;
                        case SlewDirection.SlewEast:
                        case SlewDirection.SlewLeft:
                            if (!altAzModeSet)
                            {
                                change[0] = SouthernHemisphere ? delta : -delta;
                            }
                            else
                            {
                                change[0] = delta;
                            }
                            break;
                        case SlewDirection.SlewWest:
                        case SlewDirection.SlewRight:
                            if (!altAzModeSet)
                            {
                                change[0] = SouthernHemisphere ? -delta : delta;
                            }
                            else
                            {
                                change[0] = -delta;
                            }
                            break;
                        case SlewDirection.SlewNoneRa:
                            if (_hcPrevMoveRa != null)
                            {
                                _hcPrevMoveRa.StepEnd = GetRawSteps(0);
                                if (_hcPrevMoveRa.StepEnd.HasValue && _hcPrevMoveRa.StepStart.HasValue)
                                {
                                    _hcPrevMoveRa.StepDiff = Math.Abs(_hcPrevMoveRa.StepEnd.Value - _hcPrevMoveRa.StepStart.Value);
                                }
                            }
                            break;
                        case SlewDirection.SlewNoneDec:
                            if (_hcPrevMoveDec != null)
                            {
                                _hcPrevMoveDec.StepEnd = GetRawSteps(1);
                                if (_hcPrevMoveDec.StepEnd.HasValue && _hcPrevMoveDec.StepStart.HasValue)
                                {
                                    _hcPrevMoveDec.StepDiff = Math.Abs(_hcPrevMoveDec.StepEnd.Value - _hcPrevMoveDec.StepStart.Value);
                                    HcPrevMovesDec.Add(_hcPrevMoveDec.StepDiff);
                                }
                            }
                            break;
                        case SlewDirection.SlewNorthEast:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierEast ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierEast ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                                change[0] = SouthernHemisphere ? delta : -delta;
                            }
                            else
                            {
                                change[1] = delta;
                                change[0] = delta;
                            }
                            break;
                        case SlewDirection.SlewNorthWest:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierEast ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierEast ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                                change[0] = SouthernHemisphere ? -delta : delta;
                            }
                            else
                            {
                                change[1] = delta;
                                change[0] = -delta;
                            }
                            break;
                        case SlewDirection.SlewSouthEast:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierWest ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierWest ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                                change[0] = SouthernHemisphere ? delta : -delta;
                            }
                            else
                            {
                                change[1] = -delta;
                                change[0] = delta;
                            }
                            break;
                        case SlewDirection.SlewSouthWest:
                            if (!altAzModeSet)
                            {
                                switch (SkySettings.Mount)
                                {
                                    case MountType.Simulator:
                                        change[1] = SideOfPier == PierSide.pierWest ? delta : -delta;
                                        break;
                                    case MountType.SkyWatcher:
                                        change[1] = SideOfPier == PierSide.pierWest ? -delta : delta;
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                                change[0] = SouthernHemisphere ? -delta : delta;
                            }
                            else
                            {
                                change[1] = -delta;
                                change[0] = -delta;
                            }
                            break;
                        default:
                            change[0] = 0;
                            change[1] = 0;
                            break;
                    }
                    break;
                case HcMode.Pulse:
                    HcPulseMoveAsync(speed,direction);
                    return;
                default:
                    change[0] = 0;
                    change[1] = 0;
                    break;
            }

            // Directions are all reversed because polar mount primary OTA is flipped
            if (SkySettings.AlignmentMode == AlignmentModes.algPolar && PolarMode == PolarMode.Left)
            {
                change[0] = -change[0];
                change[1] = -change[1];
            }

            // Log data to Monitor
            if (Math.Abs(change[0]) > 0 || Math.Abs(change[1]) > 0)
            {
                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Data,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{SkySettings.HcSpeed}|{direction}|{change[0]}|{change[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }

            // Set appropriate slew state
            SlewState = Math.Abs(change[0]) + Math.Abs(change[1]) > 0 ? SlewType.SlewHandpad : SlewType.SlewNone;

            // Anti-backlash compensate
            long stepsNeededDec = 0;
            if (hcAntiDec && decBacklash > 0 && _hcPrevMoveDec != null)
            {
                switch (direction)
                {
                    case SlewDirection.SlewNorth:
                    case SlewDirection.SlewUp:
                    case SlewDirection.SlewSouth:
                    case SlewDirection.SlewDown:
                    case SlewDirection.SlewNorthEast:
                    case SlewDirection.SlewNorthWest:
                    case SlewDirection.SlewSouthEast:
                    case SlewDirection.SlewSouthWest:
                        if (Math.Abs(_hcPrevMoveDec.Delta) > 0.000000 &&
                            Math.Sign(_hcPrevMoveDec.Delta) != Math.Sign(change[1]))
                        {
                            stepsNeededDec = Convert.ToInt64(HcPrevMovesDec.Sum());
                            if (stepsNeededDec >= decBacklash)
                            {
                                stepsNeededDec = decBacklash;
                            }

                            if (change[1] < 0) stepsNeededDec = -stepsNeededDec;
                        }
                        break;
                }
            }
            long stepsNeededRa = 0;
            if (hcAntiRa && Tracking && raBacklash > 0 && _hcPrevMoveRa != null)
            {
                if (direction == SlewDirection.SlewNoneRa)
                {
                    if (_hcPrevMoveRa.StepEnd.HasValue && _hcPrevMoveRa.StepStart.HasValue)
                    {
                        if (SouthernHemisphere)
                        {
                            if (_hcPrevMoveRa.StepEnd.Value > _hcPrevMoveRa.StepStart.Value)
                            {
                                stepsNeededRa = Convert.ToInt64(_hcPrevMoveRa.StepDiff);
                                if (stepsNeededRa >= raBacklash) { stepsNeededRa = raBacklash; }
                                stepsNeededRa = -Math.Abs(stepsNeededRa);
                            }
                        }
                        else
                        {
                            if (_hcPrevMoveRa.StepEnd.Value < _hcPrevMoveRa.StepStart.Value)
                            {
                                stepsNeededRa = Convert.ToInt64(_hcPrevMoveRa.StepDiff);
                                if (stepsNeededRa >= raBacklash) { stepsNeededRa = raBacklash; }
                            }
                        }
                    }
                }
            }

            //  log anti-lash moves
            if (Math.Abs(stepsNeededDec) > 0 && _hcPrevMoveDec != null)
            {
                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{_hcPrevMoveDec.Delta}|{HcPrevMovesDec.Sum()},Anti-Lash,{stepsNeededDec} of {decBacklash}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            if (Math.Abs(stepsNeededRa) > 0 && _hcPrevMoveRa != null)
            {
                monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{_hcPrevMoveRa.Direction}|{_hcPrevMoveRa.StepDiff},Anti-Lash,{stepsNeededRa} of {raBacklash}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }

            // Track previous direction moves
            switch (direction)
            {
                case SlewDirection.SlewNorth:
                case SlewDirection.SlewUp:
                case SlewDirection.SlewSouth:
                case SlewDirection.SlewDown:
                    _hcPrevMoveDec = new HcPrevMove
                    {
                        Direction = direction,
                        StartDate = HiResDateTime.UtcNow,
                        Delta = change[1],
                        StepStart = GetRawSteps(1),
                    };
                    break;
                case SlewDirection.SlewEast:
                case SlewDirection.SlewLeft:
                case SlewDirection.SlewWest:
                case SlewDirection.SlewRight:
                    _hcPrevMoveRa = new HcPrevMove
                    {
                        Direction = direction,
                        StartDate = HiResDateTime.UtcNow,
                        Delta = change[0],
                        StepStart = GetRawSteps(0),
                    };
                    break;
                case SlewDirection.SlewNoneRa:
                case SlewDirection.SlewNoneDec:
                    break;
                case SlewDirection.SlewNorthEast:
                case SlewDirection.SlewNorthWest:
                case SlewDirection.SlewSouthEast:
                case SlewDirection.SlewSouthWest:
                    _hcPrevMoveDec = new HcPrevMove
                    {
                        Direction = direction,
                        StartDate = HiResDateTime.UtcNow,
                        Delta = change[1],
                        StepStart = GetRawSteps(1),
                    };
                    _hcPrevMoveRa = new HcPrevMove
                    {
                        Direction = direction,
                        StartDate = HiResDateTime.UtcNow,
                        Delta = change[0],
                        StepStart = GetRawSteps(0),
                    };
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
            }

            // For Alt / Az mode swap to alt / az rate tracking whilst slewing
            if ((altAzModeSet) && (change[0] != 0.0 || change[1] != 0.0) && Tracking)
            {
                // Acquire the AltAz tracking lock
                while (Interlocked.CompareExchange(ref _altAzTrackingLock, -1, 0) != 0) Thread.Sleep(10);
                if (AltAzTimerIsRunning) _altAzTrackingTimer.Stop();
                SetAltAzTrackingRates(AltAzTrackingType.Rate);
            }

            // Send to mount
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    //RA Anti-backlash compensate
                    if (Math.Abs(stepsNeededDec) > 0)
                    {
                        HcPrevMovesDec.Clear();

                        var a = new CmdAxesDegrees(MountQueue.NewId);
                        var b = (double[])MountQueue.GetCommandResult(a).Result;
                        var arcSecs = Conversions.StepPerArcSec(StepsPerRevolution[1]);
                        var c = stepsNeededDec / arcSecs;
                        var d = Conversions.ArcSec2Deg(c);
                        _ = new CmdAxisGoToTarget(0, Axis.Axis2, b[1] + d);

                        // check for axis stopped
                        var stopwatch1 = Stopwatch.StartNew();
                        while (stopwatch1.Elapsed.TotalSeconds <= 2)
                        {
                            var deltaX = new CmdAxisStatus(MountQueue.NewId, Axis.Axis2);
                            var axis1Status = (AxisStatus)MountQueue.GetCommandResult(deltaX).Result;
                            if (!axis1Status.Slewing) break; // stopped doesn't report quick enough
                        }
                    }

                    // Correct position after lash correction
                    if (_hcPrevMoveDec != null) _hcPrevMoveDec.StepStart = GetRawSteps(1);

                    if (Math.Abs(stepsNeededRa) > 0)
                    {
                        var a = new CmdAxesDegrees(MountQueue.NewId);
                        var b = (double[])MountQueue.GetCommandResult(a).Result;
                        var arcSecs = Conversions.StepPerArcSec(StepsPerRevolution[0]);
                        var c = (stepsNeededRa) / arcSecs;
                        var d = Conversions.ArcSec2Deg(c);
                        _ = new CmdAxisGoToTarget(0, Axis.Axis1, b[0] + d);

                        // check for axis stopped
                        var stopwatch1 = Stopwatch.StartNew();
                        while (stopwatch1.Elapsed.TotalSeconds <= 2)
                        {
                            var deltaX = new CmdAxisStatus(MountQueue.NewId, Axis.Axis1);
                            var axis1Status = (AxisStatus)MountQueue.GetCommandResult(deltaX).Result;
                            if (!axis1Status.Slewing) break; // stopped doesn't report quick enough
                        }

                        GetRawDegrees();
                    }

                    _ = new CmdHcSlew(0, Axis.Axis1, change[0]);
                    _ = new CmdHcSlew(0, Axis.Axis2, change[1]);

                    break;
                case MountType.SkyWatcher:
                    // implement anti-backlash
                    if (Math.Abs(stepsNeededDec) > 0)
                    {
                        HcPrevMovesDec.Clear();

                        _ = new SkyAxisMoveSteps(0, AxisId.Axis2, stepsNeededDec);

                        var stopwatch = Stopwatch.StartNew();
                        while (stopwatch.Elapsed.TotalSeconds <= 2)
                        {
                            var statusy = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis2);
                            var axis2Stopped = Convert.ToBoolean(SkyQueue.GetCommandResult(statusy).Result);

                            if (!axis2Stopped) { continue; }
                            break;
                        }
                    }

                    // Correct position after lash correction
                    if (_hcPrevMoveDec != null) _hcPrevMoveDec.StepStart = GetRawSteps(1);

                    if (Math.Abs(stepsNeededRa) > 0)
                    {
                        _ = new SkyAxisMoveSteps(0, AxisId.Axis1, stepsNeededRa);
                        var stopwatch = Stopwatch.StartNew();
                        while (stopwatch.Elapsed.TotalSeconds <= 2)
                        {
                            var statusX = new SkyIsAxisFullStop(SkyQueue.NewId, AxisId.Axis1);
                            var axis1Stopped = Convert.ToBoolean(SkyQueue.GetCommandResult(statusX).Result);

                            if (!axis1Stopped) { continue; }
                            break;
                        }
                    }

                    _skyHcRate.X = change[0];
                    _skyHcRate.Y = change[1];
                    var rate = SkyGetRate();
                    _ = new SkyAxisSlew(0, AxisId.Axis1, rate.X);
                    _ = new SkyAxisSlew(0, AxisId.Axis2, rate.Y);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            // start alt / az predictive tracking again if on before hc move
            if (altAzModeSet && (change[0] == 0.0) && (change[1] == 0.0) && Tracking)
                // execute on new thread to allow responsive UI updates and AsCom transactions
                Task.Run(() =>
                    {
                        // wait for the movement to stop
                        var trackingRate = SkyGetRate();
                        AxesRateOfChange.Reset();
                        do
                        {
                            MountPositionUpdated = false;
                            // Update mount velocity
                            UpdateSteps();
                            while (!MountPositionUpdated) Thread.Sleep(50);
                            AxesRateOfChange.Update(_actualAxisX, _actualAxisY, HiResDateTime.UtcNow);
                        } while ((AxesRateOfChange.AxisVelocity - trackingRate).Length > 1.1 * CurrentTrackingRate());
                        // resume tracking
                        SkyPredictor.Set(RightAscensionXForm, DeclinationXForm, 0, 0);
                        SetTracking();
                        // release the AltAz tracking timer lock
                        _altAzTrackingLock = 0;
                        monitorItem = new MonitorEntry
                        {
                            Datetime = HiResDateTime.UtcNow,
                            Device = MonitorDevice.Server,
                            Category = MonitorCategory.Server,
                            Type = MonitorType.Information,
                            Method = MethodBase.GetCurrentMethod()?.Name,
                            Thread = Thread.CurrentThread.ManagedThreadId,
                            Message = $"|RaDec SlewNone tracking|{RightAscensionXForm}|{DeclinationXForm}"
                        };
                        MonitorLog.LogToMonitor(monitorItem);
                    }
                );
        }

        /// <summary>
        /// Starts async process from the hand controller which will continue to send pulses to mount until they are canceled
        /// </summary>
        /// <param name="speed">HC speed 1 to 8</param>
        /// <param name="direction">direction of pulse</param>
        public static async void HcPulseMoveAsync(SlewSpeed speed, SlewDirection direction)
        {
            try
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message =
                        $"{speed}|{direction}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                switch (direction)
                {
                    case SlewDirection.SlewNoneRa:
                    case SlewDirection.SlewNoneDec:
                        _ctsHcPulseGuide?.Cancel();
                        return;
                    case SlewDirection.SlewNorth:
                    case SlewDirection.SlewSouth:
                    case SlewDirection.SlewEast:
                    case SlewDirection.SlewWest:
                    case SlewDirection.SlewUp:
                    case SlewDirection.SlewDown:
                    case SlewDirection.SlewLeft:
                    case SlewDirection.SlewRight:
                        break;
                    case SlewDirection.SlewNorthEast:
                    case SlewDirection.SlewNorthWest:
                    case SlewDirection.SlewSouthEast:
                    case SlewDirection.SlewSouthWest:
                        return;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
                }

                var hpGs = SkySettings.HcPulseGuides;
                if (hpGs == null) { return; }

                var hcSpeed = (int)speed;  // selected HC speed
                var exist = hpGs.Any(x => x.Speed == hcSpeed); 
                if (!exist) { return; }  // could do a default here
            
                var hcPulseGuide = hpGs.Find(x => x.Speed == hcSpeed);
                GuideDirections pulseDirection;
                switch (direction)
                {
                    case SlewDirection.SlewNorth:
                    case SlewDirection.SlewUp:
                        pulseDirection = GuideDirections.guideNorth;
                        break;
                    case SlewDirection.SlewSouth:
                    case SlewDirection.SlewDown:
                        pulseDirection = GuideDirections.guideSouth;
                        break;
                    case SlewDirection.SlewEast:
                    case SlewDirection.SlewLeft:
                        pulseDirection = GuideDirections.guideEast;
                        break;
                    case SlewDirection.SlewWest:
                    case SlewDirection.SlewRight:
                        pulseDirection = GuideDirections.guideWest;
                        break;
                    //case SlewDirection.SlewNoneRa:
                    //    _ctsHcPulseGuide?.Cancel();
                    //    return;
                    //case SlewDirection.SlewNoneDec:
                    //    _ctsHcPulseGuide?.Cancel();
                    //    return;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
                }

                int returnCode;
                //string msg;
                switch (pulseDirection)
                {
                    case GuideDirections.guideSouth:
                    case GuideDirections.guideNorth:
                    case GuideDirections.guideWest:
                    case GuideDirections.guideEast:
                        var cts = new CancellationTokenSource();
                        _ctsHcPulseGuide = cts;
                        returnCode = await Task.Run(() =>
                        {
                            try
                            {
                                return HcPulseMove(hcPulseGuide, pulseDirection, cts.Token);
                            }
                            finally
                            {
                                Interlocked.CompareExchange(ref _ctsHcPulseGuide, null, cts);
                            }
                        }); break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
                }
                if (returnCode > 0)
                {
                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Warning,
                        Method = MonitorLog.GetCurrentMethod(),
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message =
                            $"ReturnCode:{returnCode}|{hcPulseGuide.Speed}|{hcPulseGuide.Duration}|{hcPulseGuide.Interval}|{hcPulseGuide.Rate}"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                }
            }
            catch (Exception ex)
            {
                // OperationCanceledException thrown by HcPulseMove
                var cancelled = ex is OperationCanceledException || ex.GetBaseException() is OperationCanceledException;
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Warning,
                    Method = MonitorLog.GetCurrentMethod(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = cancelled ? "HcPulseGuide cancelled by command" : "HcPulseGuides failed"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }

        }

        /// <summary>
        /// Inf loop to send pulse until token is canceled
        /// </summary>
        /// <param name="hcPulseGuide">PulseGuide object</param>
        /// <param name="pulseDirection">direction button from the HC</param>
        /// <param name="token">CancellationToken</param>
        /// <returns></returns>
        public static int HcPulseMove(HcPulseGuide hcPulseGuide,GuideDirections pulseDirection,CancellationToken token)
        {
            try
            {
                var direction = pulseDirection;
                var duration = hcPulseGuide.Duration;
                var interval = hcPulseGuide.Interval;
                if (duration <= 0){return 2;}
                if (interval < 0){return 2;}

                while (true)
                {
                    if (token.IsCancellationRequested){break;}
                    PulseGuide(direction, duration, hcPulseGuide.Rate);
                    if (token.IsCancellationRequested){break;}
                    Thread.Sleep(duration);
                    HcPulseDone = true;
                    Thread.Sleep(interval);
                    HcPulseDone = false;
                } 
                return 0;
            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Error,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{ex}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                HcPulseDone = false;
                _ctsPulseGuideDec?.Cancel();
                _ctsPulseGuideRa?.Cancel();
                return 3;
            }
        }

        /// <summary>
        /// Resets the anti-backlash for the hand controller
        /// </summary>
        private static void HcResetPrevMove(MountAxis axis)
        {
            switch (axis)
            {
                case MountAxis.Dec:
                    _hcPrevMoveDec = null;
                    break;
                case MountAxis.Ra:
                    _hcPrevMoveRa = null;
                    break;
            }
        }

        /// <summary>
        /// Sets up defaults after an established connection
        /// </summary>
        private static bool MountConnect()
        {
            if (!AsComOn) { AsComOn = true; }
            _targetRaDec = new Vector(double.NaN, double.NaN); // invalid target position
            var positions = GetDefaultPositions();
            double[] rawPositions = null;
            var counter = 0;
            int raWormTeeth;
            int decWormTeeth;
            bool positionsSet = false;
            MonitorEntry monitorItem;
            string msg;

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    // defaults
                    SimTasks(MountTaskName.MountName);
                    SimTasks(MountTaskName.MountVersion);
                    SimTasks(MountTaskName.StepsPerRevolution);
                    SimTasks(MountTaskName.StepsWormPerRevolution);
                    SimTasks(MountTaskName.CanHomeSensor);
                    SimTasks(MountTaskName.GetFactorStep);
                    SimTasks(MountTaskName.Capabilities);

                    raWormTeeth = (int)(StepsPerRevolution[0] / StepsWormPerRevolution[0]);
                    decWormTeeth = (int)(StepsPerRevolution[1] / StepsWormPerRevolution[1]);
                    WormTeethCount = new[] { raWormTeeth, decWormTeeth };
                    PecBinSteps = StepsPerRevolution[0] / (WormTeethCount[0] * 1.0) / PecBinCount;

                    // ensure the mount is stopped and not slewing - error recovery safety
                    AxesStopValidate();

                    // checks if the mount is close enough to home position to set default position. If not use the positions from the mount
                    while (rawPositions == null)
                    {
                        if (counter > 5)
                        {
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, positions[0]);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, positions[1]);
                            positionsSet = true;
                            monitorItem = new MonitorEntry
                            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"Counter exceeded:{positions[0]}|{positions[1]}" };
                            MonitorLog.LogToMonitor(monitorItem);
                            break;
                        }
                        counter++;

                        rawPositions = GetRawDegrees();
                        msg = rawPositions != null ? $"GetRawDegrees:{rawPositions[0]}|{rawPositions[1]}" : "NULL";
                        monitorItem = new MonitorEntry
                        { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = msg };
                        MonitorLog.LogToMonitor(monitorItem);

                        if (rawPositions == null || double.IsNaN(rawPositions[0]) || double.IsNaN(rawPositions[1]))
                        {
                            rawPositions = null;
                            continue;
                        }

                        //is mount parked, if so set to the default position
                        if (AtPark)
                        {
                            _ = new CmdAxisToDegrees(0, Axis.Axis1, positions[0]);
                            _ = new CmdAxisToDegrees(0, Axis.Axis2, positions[1]);
                            positionsSet = true;
                            break;
                        }

                        if (!rawPositions[0].IsBetween(-.1, .1) || !rawPositions[1].IsBetween(-.1, .1)) { continue; }

                        _ = new CmdAxisToDegrees(0, Axis.Axis1, positions[0]);
                        _ = new CmdAxisToDegrees(0, Axis.Axis2, positions[1]);
                        positionsSet = true;

                    }
                    // Update AlignmentModel settings.
                    ConnectAlignmentModel();

                    break;
                case MountType.SkyWatcher:
                    _skyHcRate = new Vector(0, 0);
                    _skyTrackingRate = new Vector(0, 0);

                    // create a command and put in queue to test connection
                    var init = new SkyGetMotorCardVersion(SkyQueue.NewId, AxisId.Axis1);
                    _ = (string)SkyQueue.GetCommandResult(init).Result;
                    if (!init.Successful && init.Exception != null)
                    {
                        init.Exception = new Exception($"{Application.Current.Resources["CheckMount"]}{Environment.NewLine}{init.Exception.Message}", init.Exception);
                        SkyErrorHandler(init.Exception);
                        return false;
                    }

                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Information,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"Voltage|{SkyServer.ControllerVoltage.ToString("F2")+ " V"}"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    InitializeSkyWatcherController();

                    // ensure the mount is stopped and not slewing - error recovery safety
                    AxesStopValidate();

                    //log current positions
                    var steps = GetRawSteps();
                    monitorItem = new MonitorEntry
                    { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"GetSteps:{steps[0]}|{steps[1]}" };
                    MonitorLog.LogToMonitor(monitorItem);

                    // checks if the mount is close enough to home position to set default position. If not use the positions from the mount
                    while (rawPositions == null)
                    {
                        if (counter > 5)
                        {
                            _ = new SkySetAxisPosition(0, AxisId.Axis1, positions[0]);
                            _ = new SkySetAxisPosition(0, AxisId.Axis2, positions[1]);
                            positionsSet = true;
                            monitorItem = new MonitorEntry
                            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"Counter exceeded:{positions[0]}|{positions[1]}" };
                            MonitorLog.LogToMonitor(monitorItem);
                            break;
                        }
                        counter++;

                        //get positions and log them
                        rawPositions = GetRawDegrees();
                        msg = rawPositions != null ? $"GetDegrees|{rawPositions[0]}|{rawPositions[1]}" : "NULL";
                        monitorItem = new MonitorEntry
                        { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = msg };
                        MonitorLog.LogToMonitor(monitorItem);

                        //if an error getting positions then stay in while loop and try again
                        if (rawPositions == null || double.IsNaN(rawPositions[0]) || double.IsNaN(rawPositions[1]))
                        {
                            rawPositions = null;
                            continue;
                        }

                        //is mount parked, if so set to the default position
                        if (AtPark)
                        {
                            _ = new SkySetAxisPosition(0, AxisId.Axis1, positions[0]);
                            _ = new SkySetAxisPosition(0, AxisId.Axis2, positions[1]);
                            positionsSet = true;
                            break;
                        }

                        //was mount powered and at 0,0  are both axes close to home?  if not then don't change current mount positions 
                        if (!rawPositions[0].IsBetween(-.1, .1) || !rawPositions[1].IsBetween(-.1, .1)) { continue; }

                        //Mount is close to home 0,0 so set the default position
                        _ = new SkySetAxisPosition(0, AxisId.Axis1, positions[0]);
                        _ = new SkySetAxisPosition(0, AxisId.Axis2, positions[1]);
                        positionsSet = true;

                    }

                    // Update AlignmentModel settings.
                    ConnectAlignmentModel();

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            msg = positionsSet ? $"SetPositions|{positions[0]}|{positions[1]}" : "PositionsNotSet";
            monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = msg };
            MonitorLog.LogToMonitor(monitorItem);

            monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"MountAxes|{_appAxes.X}|{_appAxes.Y}|Actual|{ActualAxisX}|{ActualAxisY}" };
            MonitorLog.LogToMonitor(monitorItem);

            monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"StepsPerRevolution|{StepsPerRevolution[0]}|{StepsPerRevolution[1]}" };
            MonitorLog.LogToMonitor(monitorItem);

            //Load Pec Files
            var pecMsg = string.Empty;
            PecOn = SkySettings.PecOn;
            if (File.Exists(SkySettings.PecWormFile))
            {
                LoadPecFile(SkySettings.PecWormFile);
                pecMsg += SkySettings.PecWormFile;
            }

            if (File.Exists(SkySettings.Pec360File))
            {
                LoadPecFile(SkySettings.Pec360File);
                pecMsg += ", " + SkySettings.PecWormFile;
            }

            monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"Pec: {pecMsg}" };
            MonitorLog.LogToMonitor(monitorItem);

            try
            {
                // Get the app's configuration
                var userConfig = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal);
                // User config file copy from path
                var userConfigFilepath = userConfig.FilePath;
                // User config file copy to directory path
                var logDirectoryPath = GsFile.GetLogPath();
                // Copy the user config file to the log directory
                File.Copy(userConfigFilepath, Path.Combine(logDirectoryPath, "user.config"), true);

                monitorItem = new MonitorEntry
                    { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"Copied user.config to {logDirectoryPath}" };
                MonitorLog.LogToMonitor(monitorItem);
            }
            catch (Exception e) when (e is ConfigurationErrorsException || e is ArgumentException) // All other exceptions mean app cannot function
            {
                monitorItem = new MonitorEntry
                    { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Warning, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"Cannot copy user.config. {e.Message} " };
                MonitorLog.LogToMonitor(monitorItem);
            }

            return true;
        }

        /// <summary>
        /// Start connection, queues, and events
        /// </summary>
        private static void MountStart()
        {
            var monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"{SkySettings.Mount}" };
            MonitorLog.LogToMonitor(monitorItem);

            // setup server defaults, stop auto-discovery, connect serial port, start queues
            SlewFault = null;
            Defaults();
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    Simulator.Settings.AutoHomeAxisX = (int)SkySettings.AutoHomeAxisX;
                    Simulator.Settings.AutoHomeAxisY = (int)SkySettings.AutoHomeAxisY;
                    MountQueue.Start();
                    if (MountQueue.IsRunning) { ConnectAlignmentModel(); }
                    else
                    {
                        SerialIoFailed = true;
                        throw new Exception("Failed to start simulator queue");
                    }

                    break;
                case MountType.SkyWatcher:
                    // open serial port
                    SkySystem.ConnectSerial = false;
                    SkySystem.ConnectSerial = true;
                    if (!SkySystem.ConnectSerial)
                    {
                        SerialIoFailed = true;
                        throw new SkyServerException(ErrorCode.ErrSerialFailed,
                            $"Connection Failed: {SkySystem.Error}");
                    }

                    if (!StartSkyWatcherQueue())
                    {
                        SerialIoFailed = true;
                        throw new SkyServerException(ErrorCode.ErrMount, "Failed to start sky queue");
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            // Run mount default commands and start the UI updates
            if (MountConnect())
            {
                // start with a stop - redundant but ensures the mount is not slewing
                AxesStopValidate();

                // Event to get mount positions and update UI
                StartPositionUpdateTimer();

                // Keep the PC awake and the process unthrottled while connected
                PowerRequestHelper.Acquire("GS Server: mount connected");

                // Event to update AltAz tracking rate
                _altAzTrackingTimer = new MediaTimer { Period = SkySettings.AltAzTrackingUpdateInterval, Resolution = 5 };
                _altAzTrackingTimer.Tick += AltAzTrackingTimerEvent;

                // Mount IO is usable again only once start up has fully completed
                SerialIoFailed = false;
            }
            else
            {
                SerialIoFailed = true;
                MountStop();
            }
        }

        /// <summary>
        /// Stop queues and events
        /// </summary>
        private static void MountStop()
        {
            var monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Server, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"{SkySettings.Mount}" };
            MonitorLog.LogToMonitor(monitorItem);

            PowerRequestHelper.Release();

            // Stop all asynchronous operations
            Tracking = false;
            CancelAllAsync();
            AxesStopValidate();
            StopPositionUpdateTimer();
            if (_altAzTrackingTimer != null) { _altAzTrackingTimer.Tick -= AltAzTrackingTimerEvent; }
            _altAzTrackingTimer?.Stop();
            _altAzTrackingTimer?.Dispose();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalMilliseconds < 1000) { } //change
            sw.Stop();

            if (MountQueue.IsRunning)
            {
                var mountStats = MountQueue.Statistics;
                if (mountStats != null)
                {
                    var mountStatsItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Information,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"MountQueue Session Statistics: {mountStats}"
                    };
                    MonitorLog.LogToMonitor(mountStatsItem);
                }
                MountQueue.Stop();
            }

            if (!SkyQueue.IsRunning) return;

            var skyStats = SkyQueue.Statistics;
            if (skyStats != null)
            {
                var skyStatsItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"SkyQueue Session Statistics: {skyStats}"
                };
                MonitorLog.LogToMonitor(skyStatsItem);
            }

            SkyQueue.Stop();
            SkySystem.ConnectSerial = false;
        }

        /// <summary>
        /// Teardown after the mount link has failed, no commands are sent to the mount.
        /// Keep in step with MountStop
        /// </summary>
        private static void MountStopLinkFailed()
        {
            LogSerialRecovery("Teardown|link failed, no stop commands sent to the mount", MonitorType.Warning);

            PowerRequestHelper.Release();

            StopPositionUpdateTimer();
            if (_altAzTrackingTimer != null) { _altAzTrackingTimer.Tick -= AltAzTrackingTimerEvent; }
            _altAzTrackingTimer?.Stop();
            _altAzTrackingTimer?.Dispose();

            // Stop the queue before cancelling operations so none can wait on commands for a dead link
            if (SkyQueue.IsRunning)
            {
                var skyStats = SkyQueue.Statistics;
                if (skyStats != null) { LogSerialRecovery($"SkyQueue Session Statistics: {skyStats}"); }
                SkyQueue.Stop();
            }
            SkySystem.ConnectSerial = false;
            _mountRunning = false;
            LoopCounter = 0;

            CancelAllAsync();

            // Software state only, the Tracking setter would send commands to the mount
            IsPulseGuidingDec = false;
            IsPulseGuidingRa = false;
            _trackingMode = TrackingMode.Off;
            _tracking = false;
            SkyPredictor.Reset();
            OnStaticPropertyChanged(nameof(Tracking));
            OnStaticPropertyChanged(nameof(IsMountRunning));
        }

        /// <summary>
        /// Get home axes adjusted for angle offset
        /// </summary>
        /// <param name="xAxis"></param>
        /// <param name="yAxis"></param>
        /// <returns></returns>
        public static Vector GetHomeAxes(double xAxis, double yAxis)
        {
            var home = new[] { xAxis, yAxis };
            if (SkySettings.AlignmentMode != AlignmentModes.algPolar)
            {
                home = Axes.AxesAppToMount(new[] { xAxis, yAxis });
            }
            else
            {
                var angleOffset = SouthernHemisphere ? 180.0 : 0.0;
                home[0] -= angleOffset;
                home = Axes.AzAltToAxesXy(home);
            }
            return new Vector(home[0], home[1]);
        }


        public static void MountReset()
        {
            // Load all settings
            SkySettings.Load();
            // Invalidate home axes cache so they are recomputed from updated settings
            _homeAxesValid = false;
            // Set axis positions
            _appAxisX = HomeAxes.X;
            _appAxisY = HomeAxes.Y;
        }

        /// <summary>
        /// Executes a pulse guide movement on the specified axis using AltAz coordinates for a given duration and guide
        /// rate.
        /// </summary>
        /// <remarks>This method runs the pulse guide operation asynchronously and resumes tracking after
        /// the movement completes or is cancelled. If monitoring is enabled, pulse events are logged for diagnostic or
        /// visualization purposes. The method is intended for use in telescope mount control scenarios where precise,
        /// time-limited adjustments are required.</remarks>
        /// <param name="axis">The axis to pulse guide. Specify 0 for Declination or 1 for Right Ascension.</param>
        /// <param name="guideRate">The guide rate to apply during the pulse, expressed as a multiplier of the sidereal rate.</param>
        /// <param name="duration">The duration of the pulse guide movement, in milliseconds. Must be a positive value.</param>
        /// <param name="pulseGoTo">An action to perform the pulse guide movement. Receives a cancellation token to support cooperative
        /// cancellation.</param>
        /// <param name="token">A cancellation token that can be used to cancel the pulse guide operation.</param>
        /// <param name="startedEvent">An optional event that is set when the pulse guide movement is about to begin. Can be null if notification
        /// is not required.</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if the specified axis is not 0 (Declination) or 1 (Right Ascension).</exception>
        private static void PulseGuideAltAz(int axis, double guideRate, int duration, Action<CancellationToken> pulseGoTo, CancellationToken token, ManualResetEventSlim startedEvent = null)
        {
            Task.Run(() =>
            {
                var pulseStartTime = HiResDateTime.UtcNow;
                // stop alt az tracking and set predictor Ra and Dec ready for pulse go to action
                switch (axis)
                {
                    case 0:
                        if (!IsPulseGuidingDec) 
                            StopAltAzTrackingTimer();
                        else
                            _ctsPulseGuideDec.Cancel();
                        SkyPredictor.Set(SkyPredictor.Ra - duration * 0.001 * guideRate / SiderealRate, SkyPredictor.Dec);
                        break;
                    case 1:
                        if (!IsPulseGuidingRa) 
                            StopAltAzTrackingTimer();
                        else 
                            _ctsPulseGuideRa.Cancel();
                        SkyPredictor.Set(SkyPredictor.Ra, SkyPredictor.Dec + duration * guideRate * 0.001);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(axis), axis, null);
                }
                // setup to log and graph the pulse
                var pulseEntry = new PulseEntry();
                if (MonitorPulse)
                {
                    pulseEntry.Axis = axis;
                    pulseEntry.Duration = duration;
                    pulseEntry.Rate = guideRate;
                    pulseEntry.StartTime = pulseStartTime;
                }
                // execute pulse
                startedEvent?.Set(); // Signal: mount is about to move
                pulseGoTo(token);
                // pulse movement finished or cancelled so resume tracking
                SetTracking();
                // wait for pulse duration so completion variable IsPulseGuiding remains true 
                var waitTime = (int)(pulseStartTime.AddMilliseconds(duration) - HiResDateTime.UtcNow).TotalMilliseconds;
                var updateInterval = Math.Max(duration / 20, 50);
                if (waitTime > 0)
                {
                    var stopwatch = Stopwatch.StartNew();
                    while (stopwatch.Elapsed.TotalMilliseconds < waitTime && !token.IsCancellationRequested)
                    {
                        Thread.Sleep(updateInterval);
                        UpdateSteps(); // Process positions while waiting
                    }
                }
                // log and graph pulse
                if (MonitorPulse)
                {
                    MonitorLog.LogToMonitor(pulseEntry);
                }
                if (token.IsCancellationRequested)
                {
                    var monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Warning,
                        Method = MonitorLog.GetCurrentMethod(),
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"Axis|{axis}|Async operation cancelled"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                }
                // set pulse guiding status
                switch (axis)
                {
                    case 0:
                        IsPulseGuidingRa = false;
                        break;
                    case 1:
                        IsPulseGuidingDec = false;
                        break;
                }
            });
        }

        /// <summary>
        /// Pulse commands
        /// </summary>
        /// <param name="direction">GuideDirections</param>
        /// <param name="duration">in milliseconds</param>
        /// /// <param name="altRate">alternate rate to replace the guide rate</param>
        public static ManualResetEventSlim PulseGuide(GuideDirections direction, int duration, double altRate)
        {
            if (!IsMountRunning) { throw new Exception("Mount not running"); }

            var monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Mount, Type = MonitorType.Data, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = $"{direction}|{duration}" };
            MonitorLog.LogToMonitor(monitorItem);

            var useAltRate = Math.Abs(altRate) > 0;
            
            switch (direction)
            {
                case GuideDirections.guideNorth:
                case GuideDirections.guideSouth:
                    if (duration == 0)
                    {
                        IsPulseGuidingDec = false;
                        return new ManualResetEventSlim(true);
                    }
                    HcResetPrevMove(MountAxis.Dec);
                    var decGuideRate = useAltRate ? altRate : Math.Abs(GuideRateDec);
                    switch (SkySettings.AlignmentMode)
                    {
                        case AlignmentModes.algAltAz:
                            if (direction == GuideDirections.guideSouth) { decGuideRate = -decGuideRate; }
                            break;
                        case AlignmentModes.algPolar:
                            if (SideOfPier == PierSide.pierEast)
                            {
                                if (direction == GuideDirections.guideNorth) { decGuideRate = -decGuideRate; }
                            }
                            else
                            {
                                if (direction == GuideDirections.guideSouth) { decGuideRate = -decGuideRate; }
                            }
                            if(PolarMode == PolarMode.Left) decGuideRate = -decGuideRate; // Swap direction because primary OTA is flipped
                            break;
                        case AlignmentModes.algGermanPolar:
                            if (SideOfPier == PierSide.pierEast)
                            {
                                if (direction == GuideDirections.guideNorth) { decGuideRate = -decGuideRate; }
                            }
                            else
                            {
                                if (direction == GuideDirections.guideSouth) { decGuideRate = -decGuideRate; }
                            }
                            break;
                    }

                    // Direction switched add backlash compensation
                    var decBacklashAmount = 0;
                    if (direction != LastDecDirection) decBacklashAmount = SkySettings.DecBacklash;
                    LastDecDirection = direction;
                    _ctsPulseGuideDec = new CancellationTokenSource();
                    var decStartedEvent = new ManualResetEventSlim(false);

                    switch (SkySettings.Mount)
                    {
                        case MountType.Simulator:
                            switch (SkySettings.AlignmentMode)
                            {
                                case AlignmentModes.algAltAz:
                                    IsPulseGuidingDec = true;
                                    PulseGuideAltAz((int)Axis.Axis2, decGuideRate, duration, SimPulseGoto, _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                                case AlignmentModes.algPolar:
                                    if (!SouthernHemisphere) decGuideRate = decGuideRate > 0 ? -Math.Abs(decGuideRate) : Math.Abs(decGuideRate);
                                    _ = new CmdAxisPulse(0, Axis.Axis2, decGuideRate, duration,
                                        _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                                case AlignmentModes.algGermanPolar:
                                    if (!SouthernHemisphere) decGuideRate = decGuideRate > 0 ? -Math.Abs(decGuideRate) : Math.Abs(decGuideRate);
                                    _ = new CmdAxisPulse(0, Axis.Axis2, decGuideRate, duration,
                                        _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                            }
                            break;
                        case MountType.SkyWatcher:
                            switch (SkySettings.AlignmentMode)
                            {
                                case AlignmentModes.algAltAz:
                                    IsPulseGuidingDec = true;
                                    PulseGuideAltAz((int)AxisId.Axis2, decGuideRate, duration, SkyPulseGoto, _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                                case AlignmentModes.algPolar:
                                    if (!SouthernHemisphere) decGuideRate = decGuideRate > 0 ? -Math.Abs(decGuideRate) : Math.Abs(decGuideRate);
                                    _ = new SkyAxisPulse(0, AxisId.Axis2, decGuideRate, duration, decBacklashAmount, _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                                case AlignmentModes.algGermanPolar:
                                    _ = new SkyAxisPulse(0, AxisId.Axis2, decGuideRate, duration, decBacklashAmount, _ctsPulseGuideDec.Token, decStartedEvent);
                                    break;
                            }
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                    return decStartedEvent;
                case GuideDirections.guideEast:
                case GuideDirections.guideWest:
                    if (duration == 0)
                    {
                        IsPulseGuidingRa = false;
                        return new ManualResetEventSlim(true);
                    }
                    HcResetPrevMove(MountAxis.Ra);
                    var raGuideRate = useAltRate ? altRate : Math.Abs(GuideRateRa);
                    if (SkySettings.AlignmentMode != AlignmentModes.algAltAz)
                    {
                        if (SouthernHemisphere)
                        {
                            if (direction == GuideDirections.guideWest) { raGuideRate = -raGuideRate; }
                        }
                        else
                        {
                            if (direction == GuideDirections.guideEast) { raGuideRate = -raGuideRate; }
                        }
                    }
                    else
                    {
                        if (direction == GuideDirections.guideEast) { raGuideRate = -raGuideRate; }
                    }

                    _ctsPulseGuideRa = new CancellationTokenSource();
                    var raStartedEvent = new ManualResetEventSlim(false);
                    switch (SkySettings.Mount)
                    {
                        case MountType.Simulator:
                            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                            {
                                IsPulseGuidingRa = true;
                                PulseGuideAltAz((int)Axis.Axis1, raGuideRate, duration, SimPulseGoto, _ctsPulseGuideRa.Token, raStartedEvent);
                            }
                            else
                            {
                                _ = new CmdAxisPulse(0, Axis.Axis1, raGuideRate, duration, _ctsPulseGuideRa.Token, raStartedEvent);
                            }

                            break;
                        case MountType.SkyWatcher:
                            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                            {
                                IsPulseGuidingRa = true;
                                PulseGuideAltAz((int)AxisId.Axis1, raGuideRate, duration, SkyPulseGoto, _ctsPulseGuideRa.Token, raStartedEvent);
                            }
                            else
                            {
                                _ = new SkyAxisPulse(0, AxisId.Axis1, raGuideRate, duration, 0, _ctsPulseGuideRa.Token, raStartedEvent);
                            }
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                    return raStartedEvent;
                default:
                    throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
            }
        }

        /// <summary>
        /// Reset positions for the axes.
        /// </summary>
        /// <param name="parkPosition">ParkPosition or Null for home</param>
        /// <param name="saveParkPosition"></param>
        public static void ReSyncAxes(ParkPosition parkPosition = null, bool saveParkPosition = true)
        {
            if (!IsMountRunning) { return; }
            Tracking = false;
            StopAxes();

            //set to home position
            double[] position = { HomeAxes.X, HomeAxes.Y };
            var name = "home";

            //set to park position
            if (parkPosition != null)
            {
                position = Axes.AxesAppToMount(new[] { parkPosition.X, parkPosition.Y });
                name = parkPosition.Name;
            }

            //log
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{name}|{position[0]}|{position[1]}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            switch (SkySettings.Mount) // mount type check
            {
                case MountType.Simulator:
                    SimTasks(MountTaskName.StopAxes);
                    _ = new CmdAxisToDegrees(0, Axis.Axis1, position[0]);
                    _ = new CmdAxisToDegrees(0, Axis.Axis2, position[1]);
                    break;
                case MountType.SkyWatcher:
                    SkyTasks(MountTaskName.StopAxes);
                    _ = new SkySetAxisPosition(0, AxisId.Axis1, position[0]);
                    _ = new SkySetAxisPosition(0, AxisId.Axis2, position[1]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            //all good, go ahead and set dropdown to the park position and park
            if (parkPosition != null && saveParkPosition)
            {
                ParkSelected = parkPosition;
                GoToPark();
            }

            //reset any hc moves
            HcResetPrevMove(MountAxis.Ra);
            HcResetPrevMove(MountAxis.Dec);
        }

        /// <summary>
        /// Sets up offsets from the selected tracking rate
        /// </summary>
        internal static void SetGuideRates()
        {
            var rate = CurrentTrackingRate();
            _guideRate.X = rate * SkySettings.GuideRateOffsetX;
            _guideRate.Y = rate * SkySettings.GuideRateOffsetY;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{_guideRate.X * 3600}|{_guideRate.Y * 3600}"
            };
            MonitorLog.LogToMonitor(monitorItem);

        }

        /// <summary>
        /// Create new park position from internal position
        /// </summary>
        public static void SetParkAxis(string name)
        {
            if (string.IsNullOrEmpty(name)) { name = "Empty"; }

            // convert current position
            var park = Axes.MountAxis2Mount();
            if (park == null) { return; }

            var p = new ParkPosition { Name = name, X = park[0], Y = park[1] };
            ParkSelected = p;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{name}|{park[0]}|{park[1]}|{AppAxisX}|{AppAxisY}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            Synthesizer.Speak(Application.Current.Resources["vceParkSet"].ToString());
        }

        /// <summary>
        /// Create park position, expects MountAxis2Mount already done
        /// </summary>
        private static void SetParkAxis(string name, double x, double y)
        {
            if (string.IsNullOrEmpty(name)) name = "Empty";

            var p = new ParkPosition { Name = name, X = x, Y = y };
            ParkSelected = p;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{name}|{x}|{y}"
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        /// <summary>
        /// Sets speeds for hand controller and slews in simulator
        /// </summary>
        internal static void SetSlewRates(double maxRate)
        {
            // Sky Speeds
            _slewSpeedOne = Math.Round(maxRate * 0.0034, 3);
            _slewSpeedTwo = Math.Round(maxRate * 0.0068, 3);
            _slewSpeedThree = Math.Round(maxRate * 0.047, 3);
            _slewSpeedFour = Math.Round(maxRate * 0.068, 3);
            _slewSpeedFive = Math.Round(maxRate * 0.2, 3);
            _slewSpeedSix = Math.Round(maxRate * 0.4, 3);
            _slewSpeedSeven = Math.Round(maxRate * 0.8, 3);
            SlewSpeedEight = Math.Round(maxRate * 1.0, 3);
            SkyQueue.MaxSlewRate = maxRate;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message =
                    $"{_slewSpeedOne}|{_slewSpeedTwo}|{_slewSpeedThree}|{_slewSpeedFour}|{_slewSpeedFive}|{_slewSpeedSix}|{_slewSpeedSeven}|{SlewSpeedEight}"
            };
            MonitorLog.LogToMonitor(monitorItem);

        }

        /// <summary>
        /// Set tracking on or off
        /// </summary>
        /// <param name="waitForCompletion">When true, blocks until the mount has acknowledged the queued tracking commands</param>
        /// <param name="updateAxis1">False to leave the primary axis command unsent</param>
        /// <param name="updateAxis2">False to leave the secondary axis command unsent</param>
        private static void SetTracking(bool waitForCompletion = false, bool updateAxis1 = true, bool updateAxis2 = true)
        {
            if (!IsMountRunning) { return; }

            double rateChange = 0;
            Vector rate;
            var pendingCommands = new List<Action>();
            // Set rate change for tracking mode
            switch (_trackingMode)
            {
                case TrackingMode.Off:
                    break;
                case TrackingMode.AltAz:
                    rateChange = CurrentTrackingRate();
                    break;
                case TrackingMode.EqN:
                    rateChange = CurrentTrackingRate();
                    break;
                case TrackingMode.EqS:
                    rateChange = -CurrentTrackingRate();
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    switch (SkySettings.AlignmentMode)
                    {
                        case AlignmentModes.algAltAz:
                            if (rateChange != 0)
                            {
                                SetAltAzTrackingRates(AltAzTrackingType.Predictor);
                                if (!AltAzTimerIsRunning) StartAltAzTrackingTimer();
                            }
                            else
                            {
                                if (AltAzTimerIsRunning) StopAltAzTrackingTimer();
                                _skyTrackingRate.X = 0.0;
                                _skyTrackingRate.Y = 0.0;
                            }
                            rate = SkyGetRate();
                            // Tracking applied unless MoveAxis is active
                            if (!MovePrimaryAxisActive && updateAxis1)
                            {
                                var simCmdX = new CmdAxisTracking(0, Axis.Axis1, rate.X);
                                pendingCommands.Add(() => MountQueue.GetCommandResult(simCmdX));
                            }
                            if (!MoveSecondaryAxisActive && updateAxis2)
                            {
                                var simCmdY = new CmdAxisTracking(0, Axis.Axis2, rate.Y);
                                pendingCommands.Add(() => MountQueue.GetCommandResult(simCmdY));
                            }
                            break;
                        case AlignmentModes.algPolar:
                        case AlignmentModes.algGermanPolar:
                            if (!MovePrimaryAxisActive && updateAxis1) // Set current tracking rate and RA tracking rate offset (0 if not sidereal)
                            {
                                var simTrack = new CmdAxisTracking(0, Axis.Axis1, rateChange);
                                pendingCommands.Add(() => MountQueue.GetCommandResult(simTrack));
                            }
                            if (updateAxis1)
                            {
                                var simRaRate = new CmdRaDecRate(0, Axis.Axis1, GetRaRateDirection(_rateRaDec.X));
                                pendingCommands.Add(() => MountQueue.GetCommandResult(simRaRate));
                            }
                            if (!MoveSecondaryAxisActive && updateAxis2) // Set Dec tracking rate offset (0 if not sidereal)
                            {
                                var simDecRate = new CmdRaDecRate(0, Axis.Axis2, GetDecRateDirection(_rateRaDec.Y));
                                pendingCommands.Add(() => MountQueue.GetCommandResult(simDecRate));
                            }
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                    break;
                case MountType.SkyWatcher:
                    switch (SkySettings.AlignmentMode)
                    {
                        case AlignmentModes.algAltAz:
                            if (rateChange != 0)
                            {
                                SetAltAzTrackingRates(AltAzTrackingType.Predictor);
                                if (!AltAzTimerIsRunning) StartAltAzTrackingTimer();
                            }
                            else
                            {
                                if (AltAzTimerIsRunning) StopAltAzTrackingTimer();
                                _skyTrackingRate.X = 0.0;
                                _skyTrackingRate.Y = 0.0;
                            }

                            // Get current tracking  including RA and Dec offsets
                            // Tracking applied unless MoveAxis is active
                            break;
                        case AlignmentModes.algPolar:
                        case AlignmentModes.algGermanPolar:
                            _skyTrackingRate.X = rateChange;
                            _skyTrackingRate.Y = 0.0;
                            // Get current tracking including RA and Dec offsets
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    rate = SkyGetRate(); // Get current tracking  including RA and Dec offsets
                    if (!MovePrimaryAxisActive && updateAxis1)
                    {
                        var skyCmdX = new SkyAxisSlew(0, AxisId.Axis1, rate.X);
                        pendingCommands.Add(() => SkyQueue.GetCommandResult(skyCmdX));
                    }
                    if (!MoveSecondaryAxisActive && updateAxis2)
                    {
                        var skyCmdY = new SkyAxisSlew(0, AxisId.Axis2, rate.Y);
                        pendingCommands.Add(() => SkyQueue.GetCommandResult(skyCmdY));
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (waitForCompletion)
            {
                foreach (var wait in pendingCommands) { wait(); }
            }

            // don't log if pec is on
            if (PecOn) { return; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{_trackingMode}|{rateChange * 3600}|{PecBinNow}|{SkyTrackingOffset[0]}|{SkyTrackingOffset[1]}"
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        /// <summary>
        /// Set tracking mode based on alignment mode
        /// </summary>
        public static void SetTrackingMode()
        {
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    _trackingMode = TrackingMode.AltAz;
                    break;
                case AlignmentModes.algPolar:
                case AlignmentModes.algGermanPolar:
                    _trackingMode = SouthernHemisphere ? TrackingMode.EqS : TrackingMode.EqN;
                    break;
            }
        }

        /// <summary>
        /// Shuts down everything and exists
        /// </summary>
        public static void ShutdownServer()
        {
            IsMountRunning = false;

            var monitorItem = new MonitorEntry
            { Datetime = HiResDateTime.UtcNow, Device = MonitorDevice.Server, Category = MonitorCategory.Server, Type = MonitorType.Information, Method = MethodBase.GetCurrentMethod()?.Name, Thread = Thread.CurrentThread.ManagedThreadId, Message = "MainWindow Closing" };
            MonitorLog.LogToMonitor(monitorItem);

            for (var intCounter = Application.Current.Windows.Count - 1; intCounter >= 0; intCounter--)
            {
                Application.Current.Windows[intCounter]?.Close();
            }
        }

        /// <summary>
        /// Starts slew with ra/dec coordinates
        /// </summary>
        /// <param name="rightAscension"></param>
        /// <param name="declination"></param>
        /// <param name="tracking"></param>
        /// <param name="slewStartedEvent">Optional event to signal when slew has started</param>
        public static void SlewRaDec(double rightAscension, double declination, bool tracking = false, ManualResetEvent slewStartedEvent = null)
        {
            SlewMount(new Vector(rightAscension, declination), SlewType.SlewRaDec, tracking, true, slewStartedEvent);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="position"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static double[] GetAlternatePosition(double[] position)
        {
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    return GetAlternatePositionAltAz(position);
                case AlignmentModes.algPolar:
                    return GetAlternatePositionPolar(position);
                case AlignmentModes.algGermanPolar:
                    return GetAlternatePositionGem(position);
                default:
                    throw new ArgumentOutOfRangeException(nameof(SkySettings.AlignmentMode), SkySettings.AlignmentMode, @"Unsupported alignment mode for alternate position calculation.");
            }
        }

        private const double PoleTolerance = 1.0; // degrees; within this of the pole the mount has no side

        /// <summary>
        /// Within the flip angle limits a forced flip goes to the other side of the pier, a mount at the pole
        /// goes to the normal (counterweight down) side, otherwise the current side of the pier is kept
        /// </summary>
        /// <param name="position">Normal side mount axis position</param>
        /// <returns>null to use position, otherwise the alternate axis position</returns>
        private static double[] GetAlternatePositionGem(double[] position)
        {
            // Check forced flip for a goto
            var flipGoto = FlipOnNextGoto;
            FlipOnNextGoto = false;

            // Both positions must be within the flip angle limits
            if (!IsWithinFlipLimits(position)) { return null; }
            var alt = Axes.GetAltAxisPosition(position);
            if (!IsWithinFlipLimits(alt)) { return null; }

            // position = normal side (counterweight down); alt = the other side
            var currentApp = Axes.AxesMountToApp(new[] { ActualAxisX, ActualAxisY });
            var altApp = Axes.AxesMountToApp(alt);

            // a target exactly at the pole has no other side
            if (IsThroughPole(altApp[1]) == IsThroughPole(Axes.AxesMountToApp(position)[1])) { return null; }

            var altIsCurrentSide = IsThroughPole(altApp[1]) == IsThroughPole(currentApp[1]);

            bool useAlt;
            if (flipGoto) { useAlt = !altIsCurrentSide; }                 // forced flip: other side
            // at home/pole: normal side. Inside the window the mount has slewed to a near pole target, so it has a side
            else if (IsNearPole(currentApp[1]) && !IsWithinFlipLimits(currentApp)) { useAlt = false; }
            else { useAlt = altIsCurrentSide; }                           // keep the current side

            MonitorLog.LogToMonitor(new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"flipGoto:{flipGoto}|useAlt:{useAlt}|{ActualAxisX}|{ActualAxisY}|{position[0]}|{position[1]}|{alt[0]}|{alt[1]}"
            });

            return useAlt ? alt : null;
        }

        // Same test the SideOfPier getter uses on _appAxes.Y
        private static bool IsThroughPole(double appY) =>
            !(appY < 90.0000000001 && appY > -90.0000000001);

        private static bool IsNearPole(double appY) =>
            Math.Abs(Math.Abs(appY) - 90.0) < PoleTolerance;

        // Same mapping as the SideOfPier getter (GEM)
        private static PierSide SideOfPierFromAppY(double appY)
        {
            var through = IsThroughPole(appY);
            if (SouthernHemisphere) { return through ? PierSide.pierEast : PierSide.pierWest; }
            return through ? PierSide.pierWest : PierSide.pierEast;
        }

        /// <summary>
        /// Within hardware limits and flip angle get alternate position
        /// </summary>
        /// <param name="position">Ra and Dec position</param>
        /// <returns>null or alternate position</returns>0
        private static double[] GetAlternatePositionPolar(double[] position)
        {
            // Check forced flip for a goto
            var flipGoto = FlipOnNextGoto;
            FlipOnNextGoto = false;

            // Get both possible positions using new helper
            var (normalPos, throughPolePos) = GetBothAxisPositionsPolar(position);
            var nearest = ChooseNearestAxisPosition(
                new[] { ActualAxisX, ActualAxisY },
                normalPos,
                throughPolePos);

            // If forced flip, choose opposite of nearest
            if (flipGoto)
            {
                // Log the flip
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"ForcedFlip|Nearest:{(nearest == normalPos ? "Normal" : "TP")}|Selected:{(nearest == normalPos ? "TP" : "Normal")}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                // Return the farther one (opposite of nearest)
                if (nearest == normalPos && throughPolePos != null) return throughPolePos;
                if (nearest == throughPolePos && normalPos != null) return normalPos;
                return null;  // Can't flip if only one valid
            }

            // Normal behavior: choose nearest to current position
            // Return alternate only if different from input
            if (nearest != null && nearest != position)
            {
                return nearest;
            }

            return null;  // No change needed
        }

        /// <summary>
        /// Within hardware limits get alternate position
        /// </summary>
        /// <param name="position">Ra and Dec position</param>
        /// <returns>null or alternate position</returns>
        private static double[] GetAlternatePositionAltAz(double[] position)
        {
            // Check Forced flip for a goto
            var flipGoto = FlipOnNextGoto;
            FlipOnNextGoto = false;

            // See if the target is within flip angle limits
            if (!IsWithinFlipLimits(position)) { return null; }
            var alt = Axes.GetAltAxisPosition(position);
            var cl = ChooseClosestPosition(ActualAxisX, position, alt);  //choose the closest angle to slew 
            if (flipGoto) // implement the forced flip for a goto
            {
                cl = cl == "a" ? "b" : "a"; //choose the farthest angle to slew which will flip
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"flip|{cl}|{ActualAxisX}|{position[0]}|{position[1]}|{alt[0]}|{alt[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }

            if (cl != "b") { return null; }

            return alt;
        }

        /// <summary>
        /// Calculates which pair of axis positions is closer to a given position
        /// </summary>
        /// <param name="position">X axis position</param>
        /// <param name="a">First a pair of positions</param>
        /// <param name="b">Seconds a pair of positions</param>
        /// <returns>a or b as string</returns>
        private static string ChooseClosestPosition(double position, IReadOnlyList<double> a, IReadOnlyList<double> b)
        {
            var val1 = Math.Abs(a[0] - position);
            var val2 = Math.Abs(b[0] - position);
            if (!(Math.Abs(val1 - val2) > 0)) { return "a"; }
            return val1 < val2 ? "a" : "b";
        }

        /// <summary>
        /// Calculates which pair of axis positions is closer to a given position
        /// </summary>
        /// <param name="position">X and Y axis positions</param>
        /// <param name="a">First a pair of positions</param>
        /// <param name="b">Seconds a pair of positions</param>
        /// <returns>a or b as string</returns>
        private static string ChooseClosestPositionPolar(IReadOnlyList<double> position, IReadOnlyList<double> a, IReadOnlyList<double> b)
        {
            var val1 = Math.Max(Math.Abs(a[0] - position[0]), Math.Abs(a[1] - position[1]));
            var val2 = Math.Max(Math.Abs(b[0] - position[0]), Math.Abs(b[1] - position[1]));
            if (!(Math.Abs(val1 - val2) > 0)) { return "a"; }
            return val1 < val2 ? "a" : "b";
        }

        /// <summary>
        /// Gets both possible mount axis positions (normal and through-pole) for target coordinates.
        /// </summary>
        /// <param name="position">Target mount axis position</param>
        /// <returns>
        /// Tuple containing:
        ///   normalPosition - mount axis coordinates for normal orientation (or null if violates limits)
        ///   throughPolePosition - mount axis coordinates for through-pole orientation (or null if violates limits)
        /// </returns>
        private static (double[] normalPosition, double[] throughPolePosition) GetBothAxisPositionsPolar(double[] position)
        {
            double[] pos1 = position;
            var appPosition = Axes.AxesMountToApp(position);
            double[] pos2 = Axes.AxesAppToMount(Axes.GetAltAxisPosition(appPosition));

            // Range pos2 properly for polar
            pos2[0] = Range.Range180(pos2[0]);

            // Orientation uses application axes; hardware limits use mount axes.
            bool pos1IsThroughPole = Axes.DetermineIfThroughPole(appPosition[0], appPosition[1]);

            double[] normalPos;
            double[] throughPolePos;

            if (pos1IsThroughPole)
            {
                normalPos = pos2;
                throughPolePos = pos1;
            }
            else
            {
                normalPos = pos1;
                throughPolePos = pos2;
            }

            // Validate against hardware limits
            bool normalOk = IsTargetWithinLimits(normalPos);
            bool throughPoleOk = IsTargetWithinLimits(throughPolePos);

            return (
                normalOk ? normalPos : null,
                throughPoleOk ? throughPolePos : null
            );
        }

        /// <summary>
        /// Chooses the position nearest to current mount location.
        /// </summary>
        /// <param name="currentPosition">Current mount axis position [x, y]</param>
        /// <param name="option1">First position option (or null if invalid)</param>
        /// <param name="option2">Second position option (or null if invalid)</param>
        /// <returns>Nearest valid position, or null if both invalid</returns>
        private static double[] ChooseNearestAxisPosition(
            double[] currentPosition,
            double[] option1,
            double[] option2)
        {
            if (option1 == null && option2 == null) return null;
            if (option1 == null) return option2;
            if (option2 == null) return option1;

            // Both valid, choose nearest using existing logic
            string choice = ChooseClosestPositionPolar(currentPosition, option1, option2);
            return choice == "a" ? option1 : option2;
        }

        /// <summary>
        /// Calculates if axis position is within the defined flip angle
        /// </summary>
        /// <param name="position">X-axis position of mount</param>
        /// <returns>True if within limits otherwise false</returns>
        public static bool IsWithinFlipLimits(IReadOnlyList<double> position)
        {
            var absPos0 = Math.Abs(position[0]);
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    return (SkySettings.AxisLimitX >= absPos0) && (absPos0 >= 360.0 - SkySettings.AxisLimitX);
                case AlignmentModes.algPolar:
                    return (180.0 - SkySettings.AxisLimitX <= absPos0) && (absPos0 <= SkySettings.AxisLimitX);
                case AlignmentModes.algGermanPolar:
                    return -SkySettings.HourAngleLimit < absPos0 && absPos0 < SkySettings.HourAngleLimit ||
                           180 - SkySettings.HourAngleLimit < absPos0 && absPos0 < 180 + SkySettings.HourAngleLimit;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Determines whether the specified target is reachable based on the current slew state.
        /// </summary>
        /// <remarks>This method evaluates whether the given target coordinates can be reached based on
        /// the provided slew state. For unsupported slew types, the method will return <see
        /// langword="false"/>.</remarks>
        /// <param name="target">An array of doubles representing the target coordinates. The interpretation of the
        /// coordinates depend on the specified <paramref name="slewState"/>.</param>
        /// <param name="slewState">The type of slew operation to evaluate. Must be either <see cref="SlewType.SlewRaDec"/> or <see
        /// cref="SlewType.SlewAltAz"/>. Other values are not supported.</param>
        /// <returns><see langword="true"/> if the target is reachable for the specified <paramref name="slewState"/>; otherwise,
        /// <see langword="false"/>.</returns>
        public static bool IsTargetReachable(double[] target, SlewType slewState)
        {
            // Find altitude if Ra Dec slew, otherwise use target[1] for Alt Az slew
            double altitude = (slewState == SlewType.SlewRaDec) ?
                             Coordinate.RaDec2AltAz(target[0], target[1], SkyServer.SiderealTime, SkySettings.Latitude)[0] :
                             target[1];

            // Mount hardware limits check
            switch (SkySettings.AlignmentMode)
            {
                case AlignmentModes.algAltAz:
                    // Horizon lower and upper limits
                    return true;

                case AlignmentModes.algPolar:
                    // Check if target is within hardware limits for polar mount
                    switch (slewState)
                    {
                        case SlewType.SlewRaDec:
                        case SlewType.SlewAltAz:
                            var flipOnNextGoto = FlipOnNextGoto; // Save and restore flip on next goto state
                            var isTargetReachable = IsTargetWithinLimits(MapSlewTargetToAxes(target, slewState));
                            FlipOnNextGoto = flipOnNextGoto;
                            return isTargetReachable;
                        default:
                            return false; // Other slews not implemented yet
                    }
                case AlignmentModes.algGermanPolar:
                    // No harwdare constraints for German mount
                    return true;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Starts slew with alt/az coordinates
        /// </summary>
        /// <param name="altitude"></param>
        /// <param name="azimuth"></param>
        /// <param name="slewStartedEvent">Optional event to signal when slew has started</param>
        public static void SlewAltAz(double altitude, double azimuth, ManualResetEvent slewStartedEvent = null)
        {
            SlewMount(new Vector(azimuth, altitude), SlewType.SlewAltAz, false, true, slewStartedEvent);
        }

        /// <summary>
        /// Starts slew with primary/seconday internal coordinates, not mount positions
        /// </summary>
        /// <param name="primaryAxis"></param>
        /// <param name="secondaryAxis"></param>
        /// <param name="slewState"></param>
        /// <param name="slewAsync"></param>
        public static void SlewAxes(double primaryAxis, double secondaryAxis, SlewType slewState, bool slewAsync = true)
        {
            SlewMount(new Vector(primaryAxis, secondaryAxis), slewState, false, slewAsync);
        }

        /// <summary>
        /// Initiates a slew operation to move the mount to the specified target position.
        /// </summary>
        /// <remarks>This method will only execute if the mount is running. If <paramref
        /// name="slewAsync"/> is <see langword="false"/>,  the method will block until the slew operation is complete.
        /// Otherwise, the operation will proceed asynchronously.</remarks>
        /// <param name="targetPosition">The target position to which the mount should slew, specified as a <see cref="Vector"/> with X and Y
        /// coordinates.</param>
        /// <param name="slewState">The type of slew operation to perform, specified as a <see cref="SlewType"/>.</param>
        /// <param name="tracking">A value indicating whether tracking should be enabled during the slew operation. <see langword="true"/> to
        /// enable tracking; otherwise, <see langword="false"/>. The default is <see langword="false"/>.</param>
        /// <param name="slewAsync">A value indicating whether the slew operation should be performed asynchronously. <see langword="true"/> to
        /// perform the operation asynchronously; otherwise, <see langword="false"/>. The default is <see
        /// langword="true"/>.</param>
        /// <param name="externalSlewStartedEvent"></param>
        private static void SlewMount(Vector targetPosition, SlewType slewState, bool tracking = false, bool slewAsync = true, ManualResetEvent externalSlewStartedEvent = null)
        {
            if (!IsMountRunning) { return; }
            SlewFault = null;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"from|{ActualAxisX}|{ActualAxisY}|to|{targetPosition.X}|{targetPosition.Y}|SlewType|{slewState}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            HcResetPrevMove(MountAxis.Ra);
            HcResetPrevMove(MountAxis.Dec);

            AtPark = false;
            SpeakSlewStart(slewState);

            // Use external event if provided, otherwise create internal one
            EventWaitHandle goToStartedEvent = externalSlewStartedEvent ?? new ManualResetEvent(false);

            // ReSharper disable once MoveLocalFunctionAfterJumpStatement
            void GoTo() =>
                // ReSharper disable once AccessToModifiedClosure
                // ReSharper disable once AccessToDisposedClosure
                GoToAsync(new[] { targetPosition.X, targetPosition.Y }, slewState, goToStartedEvent, tracking);
            Task goToTask = new Task(GoTo);
            Thread.Sleep(10); // brief pause to allow task to start

            // Start the go to and ALWAYS wait for the started event - IsSlewing will be set
            goToTask.Start();
            var startedSignaled = goToStartedEvent.WaitOne(5000); // true if GoToAsync already called Set()

            if (!slewAsync) goToTask.Wait();

            // Only dispose if we created it internally
            if (externalSlewStartedEvent == null)
            {
                var eventToDispose = goToStartedEvent; // capture value safely

                if (startedSignaled || goToTask.IsCompleted)
                {
                    eventToDispose.Dispose();
                }
                else
                {
                    goToTask.ContinueWith(
                        _ => eventToDispose.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        /// <summary>
        /// Stop Axes in a normal motion
        /// </summary>
        public static void StopAxes()
        {
            if (!IsMountRunning) { return; }

            AutoHomeStop = true;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{SlewState}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            CancelAllAsync();
            // Stop all MoveAxis and do not restore tracking
            MoveAxisActive = false;
            RateMovePrimaryAxis = 0.0;
            RateMoveSecondaryAxis = 0.0;
            _rateRaDec = new Vector(0, 0);

            if (!AxesStopValidate())
            {
                switch (SkySettings.Mount)
                {
                    case MountType.Simulator:
                        SimTasks(MountTaskName.StopAxes);
                        break;
                    case MountType.SkyWatcher:
                        SkyTasks(MountTaskName.StopAxes);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }

            SlewState = SlewType.SlewNone;
            Tracking = false;
            IsSop = false;
            Synthesizer.Speak(Application.Current.Resources["vceStop"].ToString());
        }

        /// <summary>
        /// Sync using az/alt
        /// </summary>
        /// <param name="targetAzimuth"></param>
        /// <param name="targetAltitude"></param>
        public static void SyncToAltAzm(double targetAzimuth, double targetAltitude)
        {
            if (!IsMountRunning) { return; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{targetAzimuth}|{targetAltitude}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            var trackingState = Tracking;
            if (trackingState)
            {
                TrackingSpeak = false;
                Tracking = false;
            }

            _altAzSync = new Vector(targetAltitude, targetAzimuth);
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    SimTasks(MountTaskName.StopAxes);
                    SimTasks(MountTaskName.SyncAltAz);
                    break;
                case MountType.SkyWatcher:
                    SkyTasks(MountTaskName.StopAxes);
                    SkyTasks(MountTaskName.SyncAltAz);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            MountPositionUpdated = false;
            while (!MountPositionUpdated)
            {
                Thread.Sleep(50);
            }

            if (trackingState)
            {
                Tracking = true;
                TrackingSpeak = true;
            }

            Synthesizer.Speak(Application.Current.Resources["vceSyncAz"].ToString());
        }

        /// <summary>
        /// Sync using ra/dec
        /// </summary>
        public static void SyncToTargetRaDec()
        {
            if (!IsMountRunning) { return; }

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Information,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $" {TargetRa}|{TargetDec}|{Tracking}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            var trackingState = Tracking;
            if (trackingState)
            {
                TrackingSpeak = false;
                Tracking = false;
            }

            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    SimTasks(MountTaskName.StopAxes);
                    if (AlignmentModel.IsAlignmentOn)
                    {
                        AddAlignmentPoint();
                    }
                    else
                    {
                        SimTasks(MountTaskName.SyncTarget);
                    }
                    break;
                case MountType.SkyWatcher:
                    SkyTasks(MountTaskName.StopAxes);
                    if (AlignmentModel.IsAlignmentOn)
                    {
                        AddAlignmentPoint();
                    }
                    else
                    {
                        SkyTasks(MountTaskName.SyncTarget);
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            MountPositionUpdated = false;
            while (!MountPositionUpdated)
            {
                Thread.Sleep(50);
            }

            if (trackingState)
            {
                if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
                {
                    // set up tracking for Alt Az
                    SkyPredictor.Set(TargetRa, TargetDec);
                    _tracking = true;
                    _trackingMode = TrackingMode.AltAz;
                    SetTracking();
                }
                Tracking = true;
                TrackingSpeak = true;
            }

            Synthesizer.Speak(Application.Current.Resources["vceSyncCoords"].ToString());
        }

        /// <summary>
        /// Check if sync is too far from RaDec position
        /// </summary>
        /// <param name="ra"></param>
        /// <param name="dec"></param>
        /// <returns>False is out of limit</returns>
        public static bool CheckRaDecSyncLimit(double ra, double dec)
        {
            if (!SkySettings.SyncLimitOn) { return true; }
            if (SkySettings.NoSyncPastMeridian) { return false; } // add more checks later if needed

            //convert ra dec to mount XY positions
            var xy = Axes.RaDecToAxesXy(new[] { ra, dec });
            //convert to app coordinates
            var target = Axes.AxesMountToApp(GetSyncedAxes(xy));

            //get current mount position in app coordinates
            var current = new[] { _appAxisX, _appAxisY };
            //compare ra dec / az alt to current mount position
            var a = Range.Range180(target[0] - current[0]);
            var b = Range.Range180(target[1] - current[1]);
            var ret = !(Math.Abs(a) > SkySettings.SyncLimit || Math.Abs(b) > SkySettings.SyncLimit);
            if (ret) return true;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Warning,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{xy[0]}|{xy[1]}|{target[0]}|{target[1]}|{current[0]}|{current[1]}|{SkySettings.SyncLimit}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            return false;

        }

        /// <summary>
        /// Check if sync is too far from AltAz position
        /// </summary>
        /// <param name="alt"></param>
        /// <param name="az"></param>
        /// <returns>False is out of limit</returns>
        public static bool CheckAltAzSyncLimit(double alt, double az)
        {
            if (!SkySettings.SyncLimitOn) { return true; }
            if (SkySettings.NoSyncPastMeridian) { return false; } // add more checks later if needed

            //convert ra dec to mount XY positions
            var xy = Axes.AzAltToAxesXy(new[] { az, alt });
            //convert to app coordinates
            var target = Axes.AxesMountToApp(GetSyncedAxes(xy));

            //get current mount position in app coordinates
            var current = new[] { _appAxisX, _appAxisY };

            if (SkySettings.AlignmentMode == AlignmentModes.algAltAz)
            {
                target[0] = az;
                target[1] = alt;
                current[0] = Range.Range360(_appAxisX);
                current[1] = _appAxisY;
            }

            //compare target to current position
            var a = Range.Range180(target[0] - current[0]);
            var b = Range.Range180(target[1] - current[1]);
            var ret = !(Math.Abs(a) > SkySettings.SyncLimit || Math.Abs(b) > SkySettings.SyncLimit);

            if (ret) return true;

            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = MonitorType.Warning,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{xy[0]}|{xy[1]}|{target[0]}|{target[1]}|{current[0]}|{current[1]}|{SkySettings.SyncLimit}"
            };
            MonitorLog.LogToMonitor(monitorItem);

            return false;
        }

        /// <summary>
        /// Maps a slew target to the corresponding axes based on the specified slew type.
        /// </summary>
        /// <remarks>The mapping behavior depends on the specified paramref name="slewType">: <list
        /// type="bullet"> <item> <description> For <see cref="SlewType.SlewRaDec"/>, the target is converted to RA/Dec
        /// axes and synchronized. </description> </item> <item> <description> For <see cref="SlewType.SlewAltAz"/>, the
        /// target is converted to Alt/Az axes. </description> </item> <item> <description> For <see
        /// cref="SlewType.SlewPark"/>, <see cref="SlewType.SlewHome"/>, or <see cref="SlewType.SlewMoveAxis"/>,  the
        /// target is converted to mount-specific axes. </description> </item> </list> If the <paramref
        /// name="slewType"/> is not recognized, the method returns the input target unchanged.</remarks>
        /// <param name="target">An array of doubles representing the target coordinates to be mapped.</param>
        /// <param name="slewType">The type of slew operation to perform, which determines how the target is mapped to axes.</param>
        /// <returns>An array of doubles representing the target coordinates mapped to the appropriate axes.</returns>
        public static double[] MapSlewTargetToAxes(double[] target, SlewType slewType)
        {
            // Convert target to axes based on slew type
            switch (slewType)
            {
                case SlewType.SlewRaDec:
                    // convert target to axis for Ra / Dec slew
                    target = Axes.RaDecToAxesXy(target);
                    // Convert to synced axes
                    target = GetSyncedAxes(target);
                    break;
                case SlewType.SlewAltAz:
                    // convert target to axis for Az / Alt slew
                    target = Axes.AzAltToAxesXy(target);
                    break;
                case SlewType.SlewHome:
                    break;
                case SlewType.SlewPark:
                    // convert to mount coordinates for park
                    target = Axes.AxesAppToMount(target);
                    break;
                case SlewType.SlewMoveAxis:
                    target = Axes.AxesAppToMount(target);
                    break;
            }
            return target;
        }

        internal static bool IsTargetWithinLimits(double[] target)
        {
            const double oneArcSec = 1.0 / 3600;
            var axisUpperLimitY = SkySettings.AxisUpperLimitY;
            var axisLowerLimitY = SkySettings.AxisLowerLimitY;
            if (SkySettings.AlignmentMode == AlignmentModes.algPolar && PolarMode == PolarMode.Left)
            {
                axisLowerLimitY = 180 - SkySettings.AxisUpperLimitY;
                axisUpperLimitY = 180 - SkySettings.AxisLowerLimitY;
            }
            return (-SkySettings.AxisLimitX - oneArcSec <= target[0] && target[0] <= SkySettings.AxisLimitX + oneArcSec) &&
                       (axisLowerLimitY <= target[1] && target[1] <= axisUpperLimitY);
        }

        /// <summary>
        /// Checks for az in plus / minus range centred on 0 degrees for slewing
        /// Eastwards and Westwards flip at 0 degrees and are always in limit
        /// </summary>
        /// <param name="az"></param>
        /// <returns></returns>
        public static bool AzEastWestTrackAtLimit(double az)
        {
            bool atLimit = false;
            if (SkySettings.AlignmentMode != AlignmentModes.algGermanPolar)
            {
                switch (GetAzDirection())
                {
                    case PierSide.pierEast:
                        atLimit = (az > SkySettings.AxisLimitX + SkySettings.AxisTrackingLimit);
                        break;
                    case PierSide.pierWest:
                        atLimit = (az < -SkySettings.AxisLimitX - SkySettings.AxisTrackingLimit);
                        break;
                }
            }
            return atLimit;
        }

        #endregion

        #region Alignment

        private static void ConnectAlignmentModel()
        {
            if (!AlignmentSettings.IsAvailable) { return; } // connecting loads and saves the alignment points file
            AlignmentModel.Connect(HomeAxes.X, HomeAxes.Y, StepsPerRevolution, AlignmentSettings.ClearModelOnStartup);
        }

        private static void AlignmentModel_Notification(object sender, NotificationEventArgs e)
        {
            // Luckily the NotificationType enum and mimics MonitorType enum.
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Alignment,
                Type = (MonitorType)e.NotificationType,
                Method = e.Method,
                Thread = e.Thread,
                Message = e.Message
            };
            MonitorLog.LogToMonitor(monitorItem);
        }
        internal static double DegToRad(double degree) { return (degree / 180.0 * Math.PI); }
        internal static double RadToDeg(double rad) { return (rad / Math.PI * 180.0); }
        private static void AddAlignmentPoint()
        {
            // At this point:
            //      SkyServer.Steps contains the current encoder positions.
            //      SkyServer.FactorStep contains the conversion from radians to steps
            // To get the target steps
            var a = Transforms.CoordTypeToInternal(TargetRa, TargetDec);
            var xy = Axes.RaDecToAxesXy(new[] { a.X, a.Y });
            var unSynced = Axes.AxesAppToMount(new[] { xy[0], xy[1] });
            var rawSteps = GetRawSteps();
            var synced = new[] { ConvertStepsToDegrees(rawSteps[0], 0), ConvertStepsToDegrees(rawSteps[1], 1) };
            if (AlignmentModel.SyncToRaDec(
                unSynced,
                synced,
                DateTime.Now))
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Alignment,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Alignment point added: Un-synced axis = {unSynced[0]}/{unSynced[1]}, RA/Dec = {a.X}/{a.Y}, Synced axis = {synced[0]}/{synced[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
            else
            {
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Alignment,
                    Type = MonitorType.Error,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Alignment point added: Un-synced axis = {unSynced[0]}/{unSynced[1]}, RA/Dec = {a.X}/{a.Y}, Synced axis = {synced[0]}/{synced[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);
            }
        }

        /// <summary>
        /// Gets the alignment model corrected target (physical) axis positions for a given calculated axis position.
        /// </summary>
        /// <param name="unsynced"></param>
        /// <returns></returns>
        public static double[] GetSyncedAxes(double[] unsynced)
        {
            if (AlignmentModel.IsAlignmentOn && SkyServer.SlewState == SlewType.SlewRaDec && !SkyServer.IsHome && !SkyServer.AtPark)
            {
                double[] synced = AlignmentModel.GetSyncedValue(unsynced);
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Alignment,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"Mapped un-synced axis angles: {unsynced[0]}/{unsynced[1]} to {synced[0]}/{synced[1]}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                // For safety, check the difference is within the max unsynced/synched difference found in the alignment model.
                var a = Math.Abs(unsynced[0] - synced[0]);
                var b = Math.Abs(unsynced[1] - synced[1]);
                double[] maxDelta = AlignmentModel.MaxDelta;
                if (Math.Abs(a) > maxDelta[0] * AlignmentModel.AlignmentWarningThreshold || Math.Abs(b) > maxDelta[1] * AlignmentModel.AlignmentWarningThreshold)
                {
                    // Log a warning message, switch off the alignment model and return the original calculated position.
                    monitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Alignment,
                        Type = MonitorType.Warning,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"Large delta: {unsynced[0]}|{unsynced[1]}|{synced[0]}|{synced[1]}|{maxDelta[0]}|{maxDelta[1]}"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    AlignmentSettings.IsAlertOn = true;
                    return unsynced;
                }
                else
                {
                    return synced;
                }
            }
            else
            {
                return unsynced;
            }
        }

        /// <summary>
        /// Get the axis positions to report for a given physical axis position.
        /// </summary>
        /// <param name="synced"></param>
        /// <returns></returns>
        private static double[] GetUnsyncedAxes(double[] synced)
        {

            if (AlignmentModel.IsAlignmentOn && SkyServer.SlewState != SlewType.SlewPark && SkyServer.SlewState != SlewType.SlewHome
                && !SkyServer.IsHome && !SkyServer.AtPark)
            {
                //var monitorItem = new MonitorEntry
                //{
                //    Datetime = HiResDateTime.UtcNow,
                //    Device = MonitorDevice.Server,
                //    Category = MonitorCategory.Alignment,
                //    Type = MonitorType.Data,
                //    Method = MethodBase.GetCurrentMethod()?.Name,
                //    Thread = Thread.CurrentThread.ManagedThreadId,
                //    Message = $"Mapped synced axis angles: {synced[0]}/{synced[1]} to {unsynced[0]}/{unsynced[1]}"
                //};
                //MonitorLog.LogToMonitor(monitorItem);
                return AlignmentModel.GetUnsyncedValue(synced);
            }

            return synced;
        }
        #endregion

        #region Server Items
        private static void PropertyChangedSkySettings(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case "AtPark":
                    if (AtPark != SkySettings.AtPark) AtPark = SkySettings.AtPark;
                    break;
                case "HomeAxisX":
                case "HomeAxisY":
                    _homeAxesValid = false;
                    break;
                case "Latitude":
                    AlignmentModel.SiteLatitude = SkySettings.Latitude;
                    _homeAxesValid = false;
                    break;
                case "Longitude":
                    AlignmentModel.SiteLongitude = SkySettings.Longitude;
                    break;
                case "Elevation":
                    AlignmentModel.SiteElevation = SkySettings.Elevation;
                    break;
                case "AlignmentMode":
                    Tracking = false;
                    SkyPredictor.Reset();
                    _homeAxesValid = false;
                    break;
            }
        }
        private static void PropertyChangedAlignmentSettings(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case "IsAlignmentOn":
                    AlignmentModel.IsAlignmentOn = AlignmentSettings.IsAlignmentOn;
                    break;
                case "ProximityLimit":
                    AlignmentModel.ProximityLimit = AlignmentSettings.ProximityLimit;
                    break;
                case "AlignmentBehaviour":
                    AlignmentModel.AlignmentBehaviour = AlignmentSettings.AlignmentBehaviour;
                    break;
                case "ActivePoints":
                    AlignmentModel.ActivePoints = AlignmentSettings.ActivePoints;
                    break;
                case "ThreePointAlgorithm":
                    AlignmentModel.ThreePointAlgorithm = AlignmentSettings.ThreePointAlgorithm;
                    break;
                case "AlignmentWarningThreshold":
                    AlignmentModel.AlignmentWarningThreshold = AlignmentSettings.AlignmentWarningThreshold;
                    break;
            }
        }
        private static void PropertyChangedSkyQueue(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case "IsPulseGuidingRa":
                    IsPulseGuidingRa = SkyQueue.IsPulseGuidingRa;
                    break;
                case "IsPulseGuidingDec":
                    IsPulseGuidingDec = SkyQueue.IsPulseGuidingDec;
                    break;
                case "Steps":
                    SetSteps(SkyQueue.Steps, SkyQueue.StepsTime);
                    MountPositionUpdated = true;
                    break;
            }
        }
        private static void PropertyChangedMountQueue(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case "IsPulseGuidingRa":
                    IsPulseGuidingRa = MountQueue.IsPulseGuidingRa;
                    break;
                case "IsPulseGuidingDec":
                    IsPulseGuidingDec = MountQueue.IsPulseGuidingDec;
                    break;
                case "Steps":
                    SetSteps(MountQueue.Steps, MountQueue.StepsTime);
                    MountPositionUpdated = true;
                    break;
            }
        }

        /// <summary>
        /// initial defaults
        /// </summary>
        private static void Defaults()
        {
            // default set for dec goto pulse
            LastDecDirection = GuideDirections.guideEast;

            // default snap port
            SnapPort1 = false;
            SnapPort2 = false;
            SnapPort1Result = false;
            SnapPort2Result = false;

            FactorStep = new[] { 0.0, 0.0 };
            StepsPerRevolution = new long[] { 12960000, 12960000 };
            WormTeethCount = new[] { 180, 180 };
            StepsWormPerRevolution = new[] { StepsPerRevolution[0] / (double)WormTeethCount[0], StepsPerRevolution[1] / (double)WormTeethCount[1] };
            SlewSettleTime = 0;

            //Pec
            PecBinCount = 100;
            Pec360Master = null;
            PecWormMaster = null;

            // reset any rates so slewing doesn't start
            _rateRaDec = new Vector(0, 0);
            _rateMoveAxes = new Vector(0, 0);
            MoveAxisActive = false;
            SlewState = SlewType.SlewNone;

            // invalidate target positions
            _targetRaDec = new Vector(double.NaN, double.NaN);
           SkyPredictor.Reset();

            //default hand control and slew rates
            SetSlewRates(SkySettings.MaxSlewRate);

            // Allows driver movements commands to process
            AsComOn = true;

            //Next goto will flip
            FlipOnNextGoto = false;

            // default guide rates
            SetGuideRates();

            Tracking = false;
            TrackingSpeak = true;
           
            StepsTimeFreq = new long[2];
            AxesVersion = new[] { "X", "Y" };
        }

        /// <summary>
        /// called from the setter property.  Used to update UI elements.  property name is not required
        /// </summary>
        /// <param name="propertyName"></param>
        private static void OnStaticPropertyChanged([CallerMemberName] string propertyName = null)
        {
            StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>
        /// Time to open my mouth
        /// </summary>
        /// <param name="slewType"></param>
        private static void SpeakSlewStart(SlewType slewType)
        {
            switch (slewType)
            {
                case SlewType.SlewNone:
                    break;
                case SlewType.SlewSettle:
                    break;
                case SlewType.SlewMoveAxis:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewing"].ToString());
                    break;
                case SlewType.SlewRaDec:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewCoords"].ToString());
                    break;
                case SlewType.SlewAltAz:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewCoords"].ToString());
                    break;
                case SlewType.SlewPark:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewPark"].ToString());
                    break;
                case SlewType.SlewHome:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewHome"].ToString());
                    break;
                case SlewType.SlewHandpad:
                    break;
                case SlewType.SlewComplete:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewComplete"].ToString());
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(slewType), slewType, null);
            }
        }

        /// <summary>
        /// Time to open my mouth
        /// </summary>
        /// <param name="slewType"></param>
        private static void SpeakSlewEnd(SlewType slewType)
        {
            switch (slewType)
            {
                case SlewType.SlewNone:
                    break;
                case SlewType.SlewSettle:
                    break;
                case SlewType.SlewMoveAxis:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewComplete"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                case SlewType.SlewRaDec:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewComplete"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                case SlewType.SlewAltAz:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewComplete"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                case SlewType.SlewPark:
                    Synthesizer.Speak(Application.Current.Resources["vceParked"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                case SlewType.SlewHome:
                    Synthesizer.Speak(Application.Current.Resources["vceHome"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                case SlewType.SlewHandpad:
                    break;
                case SlewType.SlewComplete:
                    Synthesizer.Speak(Application.Current.Resources["vceSlewComplete"].ToString());
                    Synthesizer.Beep(BeepType.SlewComplete);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(slewType), slewType, null);
            }
        }

        private static void StopPositionUpdateTimer()
        {
            lock (TimerLock)
            {
                var timer = _mediaTimer;
                _mediaTimer = null;
                if (timer == null) return;

                timer.Tick -= UpdateServerEvent;
                timer.Stop();
                timer.Dispose();
            }
        }

        private static void StartPositionUpdateTimer()
        {
            lock (TimerLock)
            {
                StopPositionUpdateTimer();
                _mediaTimer = new MediaTimer { Period = SkySettings.DisplayInterval, Resolution = 5 };
                _mediaTimer.Tick += UpdateServerEvent;
                _mediaTimer.Start();
            }
        }

        /// <summary>
        /// Update the Server and UI from the axis positions
        /// </summary>
        private static void UpdateServerEvent(object sender, EventArgs e)
        {
            var hasLock = false;
            try
            {
                // Stops the overrun of previous event not ended before next one starts
                Monitor.TryEnter(TimerLock, ref hasLock);
                if (!hasLock)
                {
                    TimerOverruns++;
                    return;
                }

                var timer = _mediaTimer;
                if (timer == null || !ReferenceEquals(sender, timer))
                {
                    return;
                }

                if (ShouldApplySkyWatcherResumeRecovery && IsResumeRecoveryInProgress)
                {
                    var gatedMonitorItem = new MonitorEntry
                    {
                        Datetime = HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Information,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = "Skipped during resume recovery"
                    };
                    MonitorLog.LogToMonitor(gatedMonitorItem);
                    return;
                }

                LoopCounter++; // increment counter

                SiderealTime = GetLocalSiderealTime(); // the time is?

                UpdateSteps(); // get step from the mount

                CheckSlewState(); // Track slewing state

                CheckHomeState(); // Track home state

                CheckAxisLimits(); //used for warning light

                CheckSpiralLimit(); // reset spiral if moved too far

                // Update UI 
                CheckPecTraining();
                IsHome = AtHome;

                switch (SkySettings.AlignmentMode)
                {
                    case AlignmentModes.algAltAz:
                        IsSideOfPier = SideOfPier;
                        break;
                    case AlignmentModes.algPolar:
                        IsSideOfPier = SideOfPier;
                        break;
                    case AlignmentModes.algGermanPolar:
                        IsSideOfPier = SideOfPier;
                        break;
                }
                if (!ReferenceEquals(timer, _mediaTimer))
                {
                    return;
                }

                timer.Period = SkySettings.DisplayInterval;

                if (LoopCounter % (ulong) Settings.Settings.ModelIntFactor == 0)
                {
                    Rotate3DModel = true;
                }
            }
            catch (Exception ex)
            {
                SkyErrorHandler(ex);
            }
            finally
            {
                if (hasLock) { Monitor.Exit(TimerLock); }
            }
        }

        /// <summary>
        /// Handles the event triggered when a low voltage condition is detected.
        /// </summary>
        /// <remarks>This method sets the <see cref="LowVoltageEventState"/> to <see langword="true"/> to
        /// indicate that a low voltage condition has occurred.</remarks>
        /// <param name="sender">The source of the event. Typically, this is the object that raised the event.</param>
        /// <param name="e">An <see cref="EventArgs"/> instance containing the event data.</param>
        private sealed class SkyWatcherStartupOptions
        {
            internal SkyWatcherStartupOptions(int[] custom360Steps, double[] customWormSteps)
            {
                Custom360Steps = custom360Steps;
                CustomWormSteps = customWormSteps;
            }

            internal int[] Custom360Steps { get; private set; }
            internal double[] CustomWormSteps { get; private set; }
        }

        /// <summary>
        /// USB removal of the mount serial port starts a recovery window instead of failing the mount immediately
        /// </summary>
        private static void SerialDisconnectedEventHandler(object sender, EventArgs e)
        {
            StartSerialRecovery(true, new MountControlException(SkyWatcher.ErrorCode.ErrNotConnected, "USB serial port removed"));
        }

        /// <summary>
        /// A serial transport failure on the command queue starts the retry recovery
        /// </summary>
        private static void SerialIoErrorEventHandler(Exception ex)
        {
            StartSerialRecovery(false, ex);
        }

        private static void LogSerialRecovery(string message, MonitorType type = MonitorType.Information)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = type,
                Method = "SerialRecovery",
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = message
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        /// <summary>
        /// Start one recovery at a time for a running SkyWatcher COM connection. The command queue keeps running
        /// and only the serial port is replaced, so queued and in-flight commands carry on once the port is restored.
        /// </summary>
        private static void StartSerialRecovery(bool usbRemoval, Exception cause)
        {
            if (SkySettings.Mount != MountType.SkyWatcher || SkySystem.ConnType != ConnectType.Com) { return; }
            // Start-up failures, a stopped mount, a failed mount and power transitions have their own handling
            if (_mountStarting || SerialIoFailed || !IsMountRunning) { return; }
            if (IsSkyWatcherSerialRecoveryActive || IsResumeRecoveryInProgress) { return; }

            lock (ResumeRecoveryLock)
            {
                if (_serialRecoveryInProgress) { return; }
                _serialRecoveryInProgress = true;
                _resumeErrorSuppressionEligible = true;
            }

            lock (PowerTransitionLock)
            {
                _powerTransitionState = PowerTransitionState.RecoveringIo;
            }

            LogSerialRecovery($"Started|{(usbRemoval ? "UsbRemoval" : "SerialIo")}|{cause?.Message}", MonitorType.Warning);

            // Leave the calling thread, the queue and USB watcher threads must not block
            Task.Run(() => ExecuteSerialRecovery(usbRemoval, cause));
        }

        private static void ExecuteSerialRecovery(bool usbRemoval, Exception cause)
        {
            try
            {
                string detail;
                var succeeded = usbRemoval ? RecoverUsbPort(out detail) : RecoverSerialIo(out detail);
                CompleteSerialRecovery(succeeded, detail, cause);
            }
            catch (OperationCanceledException ex)
            {
                LogSerialRecovery($"Abandoned|{ex.Message}", MonitorType.Warning);

                // Power recovery owns the state when it has taken over, otherwise release the recovery state
                if (!IsResumeRecoveryInProgress && CurrentPowerTransitionState == PowerTransitionState.RecoveringIo)
                {
                    lock (ResumeRecoveryLock) { _resumeErrorSuppressionEligible = false; }
                    lock (PowerTransitionLock) { _powerTransitionState = PowerTransitionState.Disconnected; }
                }
            }
            catch (Exception ex)
            {
                CompleteSerialRecovery(false, ex.Message, cause);
            }
            finally
            {
                lock (ResumeRecoveryLock) { _serialRecoveryInProgress = false; }
            }
        }

        private static void EnsureSerialRecoveryOwned()
        {
            var state = CurrentPowerTransitionState;
            if (IsResumeRecoveryInProgress || state == PowerTransitionState.Suspending || state == PowerTransitionState.Resuming)
            {
                throw new OperationCanceledException("Superseded by power transition recovery");
            }

            if (!SkyQueue.IsRunning) { throw new OperationCanceledException("Mount stopped"); }
        }

        /// <summary>
        /// Wait up to 10 seconds from detection for the USB port to return
        /// </summary>
        private static bool RecoverUsbPort(out string detail)
        {
            var port = SkySettings.Port;
            var deadline = HiResDateTime.UtcNow.AddSeconds(UsbRecoveryWindowSeconds);
            var poll = 0;
            while (true)
            {
                EnsureSerialRecoveryOwned();
                poll++;
                var present = Array.Exists(System.IO.Ports.SerialPort.GetPortNames(),
                    p => string.Equals(p, port, StringComparison.OrdinalIgnoreCase));
                var restored = present && TrySerialRestore();
                LogSerialRecovery($"UsbPoll:{poll}|Port:{port}|Present:{present}|Restored:{restored}");
                if (restored)
                {
                    detail = $"USB port {port} restored|Polls:{poll}";
                    return true;
                }

                if (HiResDateTime.UtcNow >= deadline) { break; }
                Thread.Sleep(500);
            }

            detail = $"USB port {port} not restored within {UsbRecoveryWindowSeconds} seconds";
            return false;
        }

        /// <summary>
        /// Retry after 1, 2 and 5 seconds
        /// </summary>
        private static bool RecoverSerialIo(out string detail)
        {
            for (var attempt = 1; attempt <= SerialIoRecoveryDelaysSeconds.Length; attempt++)
            {
                var delay = SerialIoRecoveryDelaysSeconds[attempt - 1];
                LogSerialRecovery($"SerialIoAttempt:{attempt}|WaitSeconds:{delay}");
                Thread.Sleep(TimeSpan.FromSeconds(delay));
                EnsureSerialRecoveryOwned();

                var restored = TrySerialRestore();
                LogSerialRecovery($"SerialIoAttempt:{attempt}|Restored:{restored}", restored ? MonitorType.Information : MonitorType.Warning);
                if (restored)
                {
                    detail = $"Serial IO restored on attempt {attempt}";
                    return true;
                }
            }

            detail = $"Serial IO not restored after {SerialIoRecoveryDelaysSeconds.Length} attempts";
            return false;
        }

        /// <summary>
        /// Reopen the port, hand it to the running queue and confirm the mount responds
        /// </summary>
        private static bool TrySerialRestore()
        {
            SkySystem.ConnectSerial = false;
            SkySystem.ConnectSerial = true;
            if (!SkySystem.ConnectSerial) { return false; }

            SkyQueue.ReplaceSerial(SkySystem.Serial);
            return TryFastResumeValidation();
        }

        /// <summary>
        /// A mount that lost power comes back with uninitialised axes and both positions at exactly zero
        /// </summary>
        private static bool MountLostPower()
        {
            try
            {
                var axes = new SkyAxesInitialized(SkyQueue.NewId);
                var initialized = SkyQueue.GetCommandResult(axes).Result;
                var notInitialized = axes.Successful && !Convert.ToBoolean(initialized);
                var steps = GetRawSteps();
                LogSerialRecovery($"PowerCheck|NotInitialized:{notInitialized}|Steps:{steps[0]}|{steps[1]}");
                return notInitialized || (steps[0] == 0.0 && steps[1] == 0.0);
            }
            catch (Exception ex)
            {
                LogSerialRecovery($"PowerCheck|Failed|{ex.Message}", MonitorType.Warning);
                return false;
            }
        }

        private static void CompleteSerialRecovery(bool succeeded, string detail, Exception cause)
        {
            lock (ResumeRecoveryLock) { _resumeErrorSuppressionEligible = false; }

            // The gate stays closed until this check is done, a mount that lost its position must be reconnected
            if (succeeded && MountLostPower())
            {
                succeeded = false;
                detail = "Serial IO restored but the mount lost power and was reinitialised, reconnect the mount";
                cause = null;
            }

            if (succeeded)
            {
                lock (PowerTransitionLock) { _powerTransitionState = PowerTransitionState.Running; }
                LogSerialRecovery($"Succeeded|{detail}");
                return;
            }

            // Update the flag before the power state so the gate never sees a gap
            SerialIoFailed = true;
            lock (PowerTransitionLock) { _powerTransitionState = PowerTransitionState.Disconnected; }
            LogSerialRecovery($"Failed|{detail}|{cause?.Message}", MonitorType.Error);

            // The link is dead so tear down without sending stop commands, then report the error to the UI
            var failure = new SkyServerException(ErrorCode.ErrSerialFailed, cause == null ? detail : $"{detail}. {cause.Message}");
            if (IsSlewing) { SlewFault = failure; }
            MountStopLinkFailed();
            AlertState = true;
            MountError = failure;
        }

        private static void LowVoltageEventSet(object sender, EventArgs e)
        {
            LowVoltageEventState = true;
            var monitorItem = new MonitorEntry
            {
                Datetime = HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Mount,
                Type = MonitorType.Error,
                Method = MethodBase.GetCurrentMethod()?.Name,
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = "Mount detected low voltage: check power supply and wiring"
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        private static double GetLocalSiderealTime()
        {
            return GetLocalSiderealTime(HiResDateTime.UtcNow);
        }

        private static double GetLocalSiderealTime(DateTime utcNow)
        {
            var gsJd = JDate.Ole2Jd(utcNow);
            return Time.Lst(JDate.Epoch2000Days(), gsJd, false, SkySettings.Longitude);
        }
        #endregion

        #region PEC & PPEC

        private static bool _pecShow;
        /// <summary>
        /// sets up bool to load a test tab
        /// </summary>
        public static bool PecShow
        {
            get => _pecShow;
            set
            {
                _pecShow = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Can mount do PPec
        /// </summary>
        public static bool CanPPec
        {
            get => _canPPec;
            private set
            {
                if (_canPPec == value) return;
                _canPPec = value;
                OnStaticPropertyChanged();
            }
        }

        public static bool CanPolarLed
        {
            get => _canPolarLed;
            private set
            {
                if (_canPolarLed == value) { return; }
                _canPolarLed = value;
                OnStaticPropertyChanged();
            }
        }

        public static bool CanAdvancedCmdSupport
        {
            get => _canAdvancedCmdSupport;
            private set
            {
                if (_canAdvancedCmdSupport == value) { return; }
                _canAdvancedCmdSupport = value;
                OnStaticPropertyChanged();
            }
        }


        /// <summary>
        /// Turn on/off mount PPec
        /// </summary>
        public static bool PPecOn
        {
            get => SkySettings.PPecOn;
            set
            {
                SkySettings.PPecOn = value;
                SkyTasks(MountTaskName.Pec);
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// turn on/off mount training
        /// </summary>
        private static bool _pPecTraining;
        public static bool PecTraining
        {
            get => _pPecTraining;
            set
            {
                if (PecTraining == value) return;
                _pPecTraining = value;
                Synthesizer.Speak(value ? Application.Current.Resources["vcePeckTrainOn"].ToString() : Application.Current.Resources["vcePeckTrainOff"].ToString());

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                SkyTasks(MountTaskName.PecTraining);
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Tracks training within mount
        /// </summary>
        private static bool _pPecTrainInProgress;
        public static bool PecTrainInProgress
        {
            get => _pPecTrainInProgress;
            private set
            {
                if (_pPecTrainInProgress == value) return;
                _pPecTrainInProgress = value;

                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Server,
                    Type = MonitorType.Information,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{value}"
                };
                MonitorLog.LogToMonitor(monitorItem);

                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Gets the current polar mode based on the alignment mode and mount type.
        /// </summary>
        public static PolarMode PolarMode
        {
            get
            {
                if (SkySettings.AlignmentMode == AlignmentModes.algPolar)
                {
                    return SkySettings.Mount == MountType.SkyWatcher ? SkySettings.PolarMode : PolarMode.Right;
                }
                else
                {
                    // default to right
                    return PolarMode.Right;
                }
            }
        }

        /// <summary>
        /// Gets the current polar mode based on the alignment mode.
        /// </summary>
        public static PolarMode PolarMode3D
        {
            get
            {
                if (SkySettings.AlignmentMode == AlignmentModes.algPolar && SkySettings.Mount == MountType.SkyWatcher)
                {
                    return SkySettings.PolarMode;
                }
                else
                {
                    // default to right
                    return PolarMode.Right;
                }
            }
        }

        /// <summary>
        /// Pec status
        /// </summary>
        public static bool PecOn
        {
            get => SkySettings.PecOn;
            set
            {
                SkySettings.PecOn = value;
                // set back to normal tracking
                if (!value && Tracking) { SetTracking(); }
                OnStaticPropertyChanged();
            }
        }

        private static Tuple<int, double, int> _pecBinNow;

        /// <summary>
        /// Pec Currently used bin for Pec
        /// </summary>
        public static Tuple<int, double, int> PecBinNow
        {
            get => _pecBinNow;
            private set
            {
                if (Equals(_pecBinNow, value)) { return; }
                _pecBinNow = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Pec Worm count bins
        /// </summary>
        public static int PecBinCount { get; private set; }

        /// <summary>
        /// Pec size by steps
        /// </summary>
        public static double PecBinSteps { get; private set; }

        /// <summary>
        /// Pec worm mode, list that holds all pec rate factors
        /// </summary>
        public static SortedList<int, Tuple<double, int>> PecWormMaster { get; private set; }

        /// <summary>
        /// Pec 360 mode, list that holds all pec rate factors
        /// </summary>
        public static SortedList<int, Tuple<double, int>> Pec360Master { get; private set; }

        /// <summary>
        /// Pec bin list that holds subset of the mater list, used as a cache
        /// </summary>
        private static SortedList<int, Tuple<double, int>> PecBinsSubs { get; set; }

        /// <summary>
        /// pPEC Monitors the mount doing pPEC training
        /// </summary>
        private static void CheckPecTraining()
        {
            switch (SkySettings.Mount)
            {
                case MountType.Simulator:
                    break;
                case MountType.SkyWatcher:
                    if (!PecTraining)
                    {
                        PecTrainInProgress = false;
                        return;
                    }

                    var pPecTrain = new SkyIsPPecInTrainingOn(SkyQueue.NewId);
                    if (bool.TryParse(Convert.ToString(SkyQueue.GetCommandResult(pPecTrain).Result), out bool bTrain))
                    {
                        PecTraining = bTrain;
                        PecTrainInProgress = bTrain;
                        if (!bTrain && PPecOn) //restart pec
                        {
                            PPecOn = false;
                            PPecOn = true;
                        }
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Pec Implement
        /// </summary>
        private static void PecCheck()
        {
            try
            {
                if (!PecOn || !Tracking || PecBinCount < 0 || IsSlewing || !PecShow) return;

                // Get axis position and range it
                var position = (int)Range.RangeDouble(Steps[0], Convert.ToDouble(StepsPerRevolution[0]));

                // calc current bin number
                var newBinNo = (int)((position + SkySettings.PecOffSet) / PecBinSteps);

                // Holder for new bin
                Tuple<double, int> pecBin = null;

                switch (SkySettings.PecMode)
                {
                    case PecMode.PecWorm:
                        newBinNo %= 100;
                        // No bin change return
                        if (PecBinNow?.Item1 == newBinNo) return;
                        if (PecWormMaster == null || PecWormMaster?.Count == 0) { return; }
                        PecWormMaster?.TryGetValue(newBinNo, out pecBin);
                        break;
                    case PecMode.Pec360:
                        // No bin change return
                        if (PecBinNow?.Item1 == newBinNo) return;
                        if (Pec360Master == null || Pec360Master?.Count == 0) { return; }
                        if (PecBinsSubs == null) { PecBinsSubs = new SortedList<int, Tuple<double, int>>(); }
                        var count = 0;
                        // search subs for new bin
                        while (PecBinsSubs.TryGetValue(newBinNo, out pecBin) == false && count < 2)
                        {
                            // stay within limits
                            var binStart = newBinNo - 100 < 0 ? 0 : newBinNo - 100;
                            var binEnd = newBinNo + 100 > StepsPerRevolution[0] - 1  //adjust for going over max?
                                ? (int)StepsPerRevolution[0] - 1
                                : newBinNo + 100;

                            // create sub list
                            PecBinsSubs.Clear();
                            for (var i = binStart; i <= binEnd; i++)
                            {
                                var mi = Tuple.Create(0.0, 0);
                                var masterResult = Pec360Master != null && Pec360Master.TryGetValue(i, out mi);
                                if (masterResult) PecBinsSubs.Add(i, mi);
                            }

                            count++;
                        }
                        if (PecBinsSubs.Count == 0)
                        {
                            throw new Exception("Pec sub not found");
                        }
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }

                // bin must exist or throw error
                if (pecBin == null) { throw new Exception($"Pec not found"); }

                var binNew = new Tuple<int, double, int>(newBinNo, pecBin.Item1, pecBin.Item2);

                // assign new bin info
                PecBinNow = binNew;

                // Send to mount
                SetTracking();
            }
            catch (Exception ex)
            {
                PecOn = false;
                var monitorItem = new MonitorEntry
                {
                    Datetime = HiResDateTime.UtcNow,
                    Device = MonitorDevice.Server,
                    Category = MonitorCategory.Mount,
                    Type = MonitorType.Error,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Message = $"{ex.Message}|{ex.StackTrace}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                MountError = ex;
            }

        }

        /// <summary>
        /// Loads both types of pec files
        /// </summary>
        /// <param name="fileName"></param>
        public static void LoadPecFile(string fileName)
        {
            var def = new PecTrainingDefinition();
            var bins = new List<PecBinData>();

            // load file
            var lines = File.ReadAllLines(fileName);
            for (var i = 0; i < lines.Length; i += 1)
            {
                var line = lines[i];
                if (line.Length == 0) { continue; }

                switch (line[0])
                {
                    case '#':
                        var keys = line.Split('=');
                        if (keys.Length != 2) { break; }

                        switch (keys[0].Trim())
                        {
                            case "#StartTime":
                                if (DateTime.TryParseExact(keys[1].Trim(), "yyyy:MM:dd:HH:mm:ss.fff",
                                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var startTime))
                                {
                                    def.StartTime = startTime;
                                }
                                break;
                            case "#StartPosition":
                                if (double.TryParse(keys[1].Trim(), out var startPosition))
                                {
                                    def.StartPosition = startPosition;
                                }
                                break;
                            case "#EndTime":
                                if (DateTime.TryParseExact(keys[1].Trim(), "yyyy:MM:dd:HH:mm:ss.fff",
                                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var endTime))
                                {
                                    def.EndTime = endTime;
                                }
                                break;
                            case "#EndPosition":
                                if (double.TryParse(keys[1].Trim(), out var endPosition))
                                {
                                    def.StartPosition = endPosition;
                                }
                                break;
                            case "#Index":
                                if (int.TryParse(keys[1].Trim(), out var index))
                                {
                                    def.Index = index;
                                }
                                break;
                            case "#Cycles":
                                if (int.TryParse(keys[1].Trim(), out var cycles))
                                {
                                    def.Cycles = cycles;
                                }
                                break;
                            case "#WormPeriod":
                                if (double.TryParse(keys[1].Trim(), out var wormPeriod))
                                {
                                    def.WormPeriod = wormPeriod;
                                }
                                break;
                            case "#WormTeeth":
                                if (int.TryParse(keys[1].Trim(), out var wormTeeth))
                                {
                                    def.WormTeeth = wormTeeth;
                                }
                                break;
                            case "#WormSteps":
                                if (double.TryParse(keys[1].Trim(), out var wormSteps))
                                {
                                    def.WormSteps = wormSteps;
                                }
                                break;
                            case "#TrackingRate":
                                if (double.TryParse(keys[1].Trim(), out var trackingRate1))
                                {
                                    def.TrackingRate = trackingRate1;
                                }
                                break;
                            case "#PositionOffset":
                                if (double.TryParse(keys[1].Trim(), out var positionOffset))
                                {
                                    def.PositionOffset = positionOffset;
                                }
                                break;
                            case "#Ra":
                                if (double.TryParse(keys[1].Trim(), out var ra))
                                {
                                    def.Ra = ra;
                                }
                                break;
                            case "#Dec":
                                if (double.TryParse(keys[1].Trim(), out var dec))
                                {
                                    def.Dec = dec;
                                }
                                break;
                            case "#BinCount":
                                if (int.TryParse(keys[1].Trim(), out var binCount))
                                {
                                    def.BinCount = binCount;
                                }
                                break;
                            case "#BinSteps":
                                if (double.TryParse(keys[1].Trim(), out var binSteps))
                                {
                                    def.BinSteps = binSteps;
                                }
                                break;
                            case "#BinTime":
                                if (double.TryParse(keys[1].Trim(), out var binTime))
                                {
                                    def.BinTime = binTime;
                                }
                                break;
                            case "#StepsPerSec":
                                if (double.TryParse(keys[1].Trim(), out var stepsPerSec))
                                {
                                    def.StepsPerSec = stepsPerSec;
                                }
                                break;
                            case "#StepsPerRev":
                                if (double.TryParse(keys[1].Trim(), out var stepsPerRev))
                                {
                                    def.StepsPerRev = stepsPerRev;
                                }
                                break;
                            case "#InvertCapture":
                                if (bool.TryParse(keys[1].Trim(), out var invertCapture))
                                {
                                    def.InvertCapture = invertCapture;
                                }
                                break;
                            case "#FileName":
                                if (File.Exists(keys[1].Trim()))
                                {
                                    def.FileName = keys[1].Trim();
                                }
                                break;
                            case "#FileType":
                                if (Enum.TryParse<PecFileType>(keys[1].Trim(), true, out var fileType))
                                {
                                    def.FileType = fileType;
                                }
                                break;
                        }
                        break;
                    default:
                        var data = line.Split('|');
                        if (data.Length != 3) { break; }
                        var bin = new PecBinData();
                        if (int.TryParse(data[0].Trim(), out var binNumber))
                        {
                            bin.BinNumber = binNumber;
                        }
                        if (double.TryParse(data[1].Trim(), out var binFactor))
                        {
                            bin.BinFactor = binFactor;
                        }
                        if (int.TryParse(data[2].Trim(), out var binUpdates))
                        {
                            bin.BinUpdates = binUpdates;
                        }
                        if (binFactor > 0 && binFactor < 2) { bins.Add(bin); }
                        break;
                }
            }

            // validate
            var msg = string.Empty;
            var paramError = false;

            if (def.FileType != PecFileType.GsPecWorm && def.FileType != PecFileType.GsPec360)
            {
                paramError = true;
                msg = $"FileType {def.FileType}";
            }
            if (def.BinCount != PecBinCount)
            {
                paramError = true;
                msg = $"BinCount {def.BinCount}|{PecBinCount}";
            }
            if (Math.Abs(def.BinSteps - PecBinSteps) > 0.000000001)
            {
                paramError = true;
                msg = $"BinSteps {def.BinSteps}|{PecBinSteps}";
            }
            if (Math.Abs((long)def.StepsPerRev - StepsPerRevolution[0]) > 0.000000001)
            {
                paramError = true;
                msg = $"StepsPerRev{def.StepsPerRev}|{StepsPerRevolution[0]}";
            }
            if (def.WormTeeth != WormTeethCount[0])
            {
                paramError = true;
                msg = $"WormTeeth {def.WormTeeth}|{WormTeethCount[0]}";
            }
            switch (def.FileType)
            {
                case PecFileType.GsPecWorm:
                    if (def.BinCount == bins.Count) { break; }
                    paramError = true;
                    msg = $"BinCount {PecFileType.GsPecWorm}";
                    break;
                case PecFileType.GsPec360:
                    if (bins.Count == (int)(def.StepsPerRev / def.BinSteps)) { break; }
                    paramError = true;
                    msg = $"BinCount {PecFileType.GsPec360}";
                    break;
                case PecFileType.GsPecDebug:
                    paramError = true;
                    msg = $"BinCount {PecFileType.GsPecDebug}";
                    break;
                default:
                    paramError = true;
                    msg = "FileType Error";
                    break;
            }

            if (paramError) { throw new Exception($"Error Loading Pec File ({msg})"); }

            bins = CleanUpBins(bins);

            // load to master
            switch (def.FileType)
            {
                case PecFileType.GsPecWorm:
                    var master = MakeWormMaster(bins);
                    UpdateWormMaster(master, PecMergeType.Replace);
                    SkySettings.PecWormFile = fileName;
                    break;
                case PecFileType.GsPec360:
                    SkySettings.Pec360File = fileName;
                    break;
                case PecFileType.GsPecDebug:
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

        }

        /// <summary>
        /// Corrects missing bins
        /// </summary>
        /// <returns>new list of bins</returns>
        public static List<PecBinData> CleanUpBins(IReadOnlyCollection<PecBinData> bins)
        {
            if (bins == null) { return null; }

            // Correct for missing bins
            var sortedList = bins.OrderBy(o => o.BinNumber).ToList();
            var validBins = new List<PecBinData>();
            for (var i = sortedList[0].BinNumber; i <= sortedList[sortedList.Count - 1].BinNumber; i++)
            {
                var result = sortedList.Find(o => o.BinNumber == i);
                validBins.Add(result ?? new PecBinData { BinFactor = 1.0, BinNumber = i });
            }

            validBins = validBins.OrderBy(o => o.BinNumber).ToList();
            return validBins;
        }

        /// <summary>
        /// Creates a new master list using 100 bins
        /// </summary>
        /// <param name="bins"></param>
        /// <returns></returns>
        public static SortedList<int, Tuple<double, int>> MakeWormMaster(IReadOnlyList<PecBinData> bins)
        {
            // find the start of a worm period
            var index = 0;
            for (var i = 0; i < bins.Count; i++)
            {
                var binNo = bins[i].BinNumber * 1.0 / PecBinCount;
                var remainder = binNo % 1;
                if (remainder != 0) { continue; }
                index = i;
                break;
            }
            if (double.IsNaN(index)) { return null; }

            // create new bin set, zero based on worm start position
            var orderBins = new List<PecBinData>();
            for (var i = index; i < PecBinCount; i++)
            {
                orderBins.Add(bins[i]);
            }
            for (var i = 0; i < index; i++)
            {
                orderBins.Add(bins[i]);
            }

            // create master set of bins using train data
            var binsMaster = new SortedList<int, Tuple<double, int>>();
            for (var j = 0; j < PecBinCount; j++)
            {
                binsMaster.Add(j, new Tuple<double, int>(orderBins[j].BinFactor, 1));
            }
            return binsMaster;
        }

        /// <summary>
        /// Updates the server pec master list with applied bins
        /// </summary>
        /// <param name="mBins"></param>
        /// <param name="mergeType"></param>
        public static void UpdateWormMaster(SortedList<int, Tuple<double, int>> mBins, PecMergeType mergeType)
        {
            if (mBins == null) { return; }
            if (PecWormMaster == null) { mergeType = PecMergeType.Replace; }
            if (PecWormMaster?.Count != mBins.Count) { mergeType = PecMergeType.Replace; }

            switch (mergeType)
            {
                case PecMergeType.Replace:
                    PecWormMaster = mBins;
                    SkySettings.PecOffSet = 0; // reset offset
                    return;
                case PecMergeType.Merge:
                    var pecBins = PecWormMaster;
                    if (pecBins == null)
                    {
                        PecWormMaster = mBins;
                        SkySettings.PecOffSet = 0;
                        return;
                    }
                    for (var i = 0; i < mBins.Count; i++)
                    {
                        if (double.IsNaN(pecBins[i].Item1))
                        {
                            pecBins[i] = new Tuple<double, int>(mBins[i].Item1, 1);
                            continue;
                        }

                        var updateCount = pecBins[i].Item2;
                        if (updateCount < 1) { updateCount = 1; }
                        updateCount++;
                        var newFactor = (pecBins[i].Item1 * updateCount + mBins[i].Item1) / (updateCount + 1);
                        var newBin = new Tuple<double, int>(newFactor, updateCount);
                        pecBins[i] = newBin;

                    }
                    PecWormMaster = pecBins;
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mergeType), mergeType, null);
            }
        }
        #endregion
    }
}