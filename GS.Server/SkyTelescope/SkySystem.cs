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
using GS.Shared;
using GS.Shared.Transport;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace GS.Server.SkyTelescope
{
    public static class SkySystem
    {
        public static event PropertyChangedEventHandler StaticPropertyChanged;
        private static long _idCount;
        public static readonly ConcurrentDictionary<long, ClientInfo> ConnectStates;
        private static readonly object HardwareLock = new object();
        private static int _pendingOps;
        private static long _totalConnects;
        private static long _totalDisconnects;

        /// <summary>
        /// Per COM object connection record, created with the object and removed when it is released
        /// </summary>
        public class ClientInfo
        {
            public bool Connected;
            public int ConnectRequests;
            public int DisconnectRequests;
            public int ConnectFailures;
        }

        /// <summary>
        /// True when the mount was connected from the UI or command line
        /// </summary>
        public static bool UiConnected { get; private set; }

        static SkySystem()
        {
            ConnectStates = new ConcurrentDictionary<long, ClientInfo>();
            _idCount = 0;
            DiscoverSerialDevices();
        }

        public static ISerialPort Serial { get; private set; }

        private static IList<string> _devices;

        /// <summary>
        /// com and remote ip ports
        /// </summary>
        public static IList<string> Devices
        {
            get => _devices;
            private set
            {
                _devices = value;
                OnStaticPropertyChanged();
            }
        }

        /// <summary>
        /// Hardware is up and held by the UI or at least one ASCOM client
        /// </summary>
        public static bool Connected => !Connecting && SkyServer.IsMountRunning && (UiConnected || ConnectedCount > 0);

        /// <summary>
        /// Number of driver instances currently registered as connected
        /// </summary>
        public static int ConnectedCount => ConnectStates.Values.Count(c => c.Connected);

        public static bool Connecting => Volatile.Read(ref _pendingOps) > 0;

        public static Exception Error { get; private set; }

        public static ConnectType ConnType { get; private set; }

        /// <summary>
        /// Creates the connection record for a new COM object
        /// </summary>
        public static void Register(long id)
        {
            ConnectStates.TryAdd(id, new ClientInfo());
        }

        /// <summary>
        /// Blocking connect or disconnect of one client. Throws if the mount fails to start.
        /// </summary>
        public static void SetConnected(long id, bool value)
        {
            lock (HardwareLock)
            {
                var info = ConnectStates.GetOrAdd(id, _ => new ClientInfo());
                if (value)
                {
                    info.ConnectRequests++;
                    Interlocked.Increment(ref _totalConnects);
                    try
                    {
                        EnsureHardwareRunning();
                        info.Connected = true;
                    }
                    catch
                    {
                        info.ConnectFailures++;
                        LogClient(id, "ConnectFailed", info);
                        throw;
                    }
                }
                else
                {
                    info.DisconnectRequests++;
                    Interlocked.Increment(ref _totalDisconnects);
                    info.Connected = false;
                }
                LogClient(id, value ? "Connect" : "Disconnect", info);
            }
        }

        /// <summary>
        /// Non-blocking connect or disconnect. Connecting is true on return unless already in the requested state.
        /// </summary>
        public static void BeginSetConnected(long id, bool value)
        {
            lock (HardwareLock)
            {
                if (ConnectStates.TryGetValue(id, out var info) && info.Connected == value && (!value || Connected)) return;
                Interlocked.Increment(ref _pendingOps);
            }

            System.Threading.Tasks.Task.Run(() =>
            {
                try { SetConnected(id, value); }
                catch (Exception ex) { Error = ex; }
                finally { Interlocked.Decrement(ref _pendingOps); }
            });
        }

        private static void EnsureHardwareRunning()
        {
            if (SkyServer.IsMountRunning) return;

            // Clients registered against hardware that has since stopped are stale
            foreach (var c in ConnectStates.Values) c.Connected = false;

            Interlocked.Increment(ref _pendingOps);
            try
            {
                SkyServer.IsMountRunning = true;
                var connectionTimer = Stopwatch.StartNew();
                // Wait for two server event loop updates or 5 second timeout
                while (SkyServer.LoopCounter < 2 && connectionTimer.ElapsedMilliseconds < 5000)
                    Thread.Sleep(100);
                if (!SkyServer.IsMountRunning || SkyServer.SerialIoFailed)
                    throw new InvalidOperationException($"Mount failed to start|{SkySettings.Mount}|{SkySettings.Port}|{Error?.Message}");
            }
            catch
            {
                // roll back a half started mount
                try { if (SkyServer.IsMountRunning) SkyServer.IsMountRunning = false; } catch { /* original error is reported */ }
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _pendingOps);
            }
        }

        /// <summary>
        /// Called when the UI starts or stops the mount. Any ASCOM connections are cleared as the hardware state changed.
        /// </summary>
        public static void SetUiConnected(bool value)
        {
            lock (HardwareLock)
            {
                foreach (var c in ConnectStates.Values) c.Connected = false;
                UiConnected = value;
            }
        }

        /// <summary>
        /// Removes the record of a driver instance whose COM object has been released.
        /// </summary>
        /// <param name="id">driver instance id</param>
        /// <param name="reason">why the entry is being removed, for the log</param>
        /// <returns>true if the instance was still connected</returns>
        public static bool ReleaseInstance(long id, string reason)
        {
            var removed = ConnectStates.TryRemove(id, out var info);
            var wasConnected = removed && info.Connected;
            LogClient(id, $"Release|{reason}", info, wasConnected ? MonitorType.Warning : MonitorType.Debug);
            return wasConnected;
        }

        private static void LogClient(long id, string action, ClientInfo info, MonitorType type = MonitorType.Debug)
        {
            var monitorItem = new MonitorEntry
            {
                Datetime = Principles.HiResDateTime.UtcNow,
                Device = MonitorDevice.Server,
                Category = MonitorCategory.Server,
                Type = type,
                Method = "SetConnected",
                Thread = Thread.CurrentThread.ManagedThreadId,
                Message = $"{action}|{id}|Connected|{info?.Connected}|Connects|{info?.ConnectRequests}|Disconnects|{info?.DisconnectRequests}|Failures|{info?.ConnectFailures}|TotalConnects|{Interlocked.Read(ref _totalConnects)}|TotalDisconnects|{Interlocked.Read(ref _totalDisconnects)}|Clients|{ConnectedCount}|UI|{UiConnected}"
            };
            MonitorLog.LogToMonitor(monitorItem);
        }

        public static void DiscoverSerialDevices()
        {
            var list = new List<string>();
            var allPorts = SerialPort.GetPortNames();
            foreach (var port in allPorts)
            {
                if (string.IsNullOrEmpty(port)) continue;
                var portNumber = Strings.GetNumberFromString(port);
                if (!(portNumber >= 1)) continue;
                if (!list.Contains(port))
                {
                    list.Add(port);
                }
            }

            if (!list.Contains(SkySettings.Port))
            {
                list.Add(SkySettings.Port);
            }
            Devices = list;
        }

        public static void AddRemoteIp(string ip)
        {
            var list = Devices;
            if (list.Contains(ip)) return;
            list.Add(ip);
            Devices = list;
            SkySettings.Port = ip;
        }

        public static bool ConnectSerial
        {
            get => Serial?.IsOpen == true;
            internal set
            {
                try
                {
                    Serial?.Dispose();
                    Serial = null;
                    if(ConnType != ConnectType.None){ConnType = ConnectType.None;}

                    if (value)
                    {
                        var readTimeout = TimeSpan.FromMilliseconds(SkySettings.ReadTimeout);
                        if (SkySettings.Port.Contains("COM"))
                        {
                            var options = SerialOptions.DiscardNull
                                | (SkySettings.DtrEnable ? SerialOptions.DtrEnable : SerialOptions.None)
                                | (SkySettings.RtsEnable ? SerialOptions.RtsEnable : SerialOptions.None);

                            Serial = new GsSerialPort(
                                SkySettings.Port,
                                (int)SkySettings.BaudRate,
                                readTimeout,
                                SkySettings.HandShake,
                                Parity.None,
                                StopBits.One,
                                SkySettings.DataBits,
                                options);
                            ConnType = ConnectType.Com;
                        }
                        else
                        {
                            var endpoint = CreateIpEndPoint(SkySettings.Port);
                            Serial = new SerialOverUdpPort(endpoint, readTimeout);
                            ConnType = ConnectType.Wifi;
                        }
                        Serial?.Open();
                    }
                    OnStaticPropertyChanged();
                }
                catch (Exception ex)
                {
                    Error = ex;
                    var monitorItem = new MonitorEntry
                    {
                        Datetime = Principles.HiResDateTime.UtcNow,
                        Device = MonitorDevice.Server,
                        Category = MonitorCategory.Server,
                        Type = MonitorType.Warning,
                        Method = MethodBase.GetCurrentMethod()?.Name,
                        Thread = Thread.CurrentThread.ManagedThreadId,
                        Message = $"{ex.Message}|{ex.InnerException?.Message}"
                    };
                    MonitorLog.LogToMonitor(monitorItem);
                    Serial = null;
                    ConnType = ConnectType.None;
                }
            }
        }

        /// <summary>
        /// Handles IPv4 and IPv6 notation.
        /// </summary>
        /// <param name="endPoint"></param>
        /// <returns></returns>
        private static IPEndPoint CreateIpEndPoint(string endPoint)
        {
            var ep = endPoint.Split(':');
            if (ep.Length < 2) {throw new FormatException("Invalid endpoint format");}
            IPAddress ip;
            if (ep.Length > 2)
            {
                if (!IPAddress.TryParse(string.Join(":", ep, 0, ep.Length - 1), out ip))
                {
                    throw new FormatException("Invalid ip-address");
                }
            }
            else
            {
                if (!IPAddress.TryParse(ep[0], out ip))
                {
                    throw new FormatException("Invalid ip-address");
                }
            }

            return !int.TryParse(ep[ep.Length - 1], NumberStyles.None, NumberFormatInfo.CurrentInfo, out var port)
                ? throw new FormatException("Invalid port")
                : new IPEndPoint(ip, port);
        }

        /// <summary>
        /// Get a thread-safe, unique ID.
        /// </summary>
        /// <returns></returns>
        public static long GetId() => Interlocked.Increment(ref _idCount);
        private static void OnStaticPropertyChanged([CallerMemberName] string propertyName = null)
        {
            StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
        }
    }
}
