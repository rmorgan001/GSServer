using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace GS.Shared.Transport
{
    public sealed class SerialOverUdpPort : UdpClient, ISerialPort
    {
        private readonly IPEndPoint _remoteEndpoint;

        public SerialOverUdpPort(IPEndPoint remoteEndpoint, TimeSpan readTimeout)
        {
            _remoteEndpoint = remoteEndpoint;
            ReadTimeout = (int)readTimeout.TotalMilliseconds;
        }
        public int ReadTimeout { get; }
        public bool IsOpen => Client.Connected;
        /// <summary>
        /// Throws away any datagrams that have arrived and have not been read
        /// </summary>
        public void DiscardInBuffer()
        {
            while (ReadExisting().Length > 0) { }
        }
        public void DiscardOutBuffer(){}
        public void Open()
        {
            try
            {
                Connect(_remoteEndpoint);
            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Type = MonitorType.Error,
                    Category = MonitorCategory.Other,
                    Datetime = DateTime.UtcNow,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Device = MonitorDevice.Server,
                    Message = $"{_remoteEndpoint}|{ex.Message}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                throw;
            }
        }
        /// <summary>
        /// Returns the next datagram that has arrived, or an empty string. Each datagram is returned once.
        /// </summary>
        public string ReadExisting()
        {
            try
            {
                if (Client == null || Available <= 0) { return string.Empty; }
                IPEndPoint ep = null;
                var bytes = Receive(ref ep);
                return Encoding.Default.GetString(bytes);
            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Type = MonitorType.Error,
                    Category = MonitorCategory.Other,
                    Datetime = DateTime.UtcNow,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Device = MonitorDevice.Server,
                    Message = $"SerialOverUdpPort|{_remoteEndpoint}|Receive|{ex.Message}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                Client?.Close();
                return string.Empty;
            }
        }
        public void Write(string data)
        {
            try
            {
                var bytes = new byte[data.Length];
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)data[i];
                }

                _ = Send(bytes, bytes.Length);
                // Debug.WriteLine("Cmd: " + Encoding.Default.GetString(bytes));
            }
            catch (Exception ex)
            {
                var monitorItem = new MonitorEntry
                {
                    Type = MonitorType.Error,
                    Category = MonitorCategory.Other,
                    Datetime = DateTime.UtcNow,
                    Method = MethodBase.GetCurrentMethod()?.Name,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                    Device = MonitorDevice.Server,
                    Message = $"|{_remoteEndpoint}|Error|{ex.Message}"
                };
                MonitorLog.LogToMonitor(monitorItem);
                throw;
            }
        }
    }
}
