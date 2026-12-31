// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace MCDesktop
{
    /// <summary>
    /// 行分隔 JSON 的 TCP 服务端。取代原 Python 核心的 Notifier：
    /// C# 自己监听 127.0.0.1:45872，接收 UI 的指令（cmd），
    /// 并允许把内部状态变化主动广播给所有已连接客户端。
    /// </summary>
    public sealed class NetworkServer : IDisposable
    {
        public const string DefaultHost = "127.0.0.1";
        public const int DefaultPort = 45872;

        private sealed class ClientConnection
        {
            public TcpClient Tcp;
            public NetworkStream Stream;
            public readonly object WriteLock = new object();
            public string Remote;
            public volatile bool Closed;
        }

        private readonly string _host;
        private readonly int _port;
        private readonly List<ClientConnection> _clients = new List<ClientConnection>();
        private readonly object _clientsLock = new object();

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private bool _disposed;

        /// <summary>与服务端一致的 JSON 选项：中文不转义、紧凑输出、保留属性名大小写。</summary>
        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };

        /// <summary>
        /// 收到一行指令后的处理回调；返回值会作为回执写回该连接（返回 null 表示不回执）。
        /// 回调运行在客户端线程上，需要访问界面状态时应由实现方自行调度到 UI 线程。
        /// </summary>
        public Func<JsonElement, object> CommandHandler { get; set; }

        /// <summary>连接数量变化（可用于状态显示）。</summary>
        public event Action<int> ClientCountChanged;

        public NetworkServer(string host = DefaultHost, int port = DefaultPort)
        {
            _host = host;
            _port = port;
        }

        public string Endpoint => $"{_host}:{_port}";

        public int ClientCount
        {
            get
            {
                lock (_clientsLock)
                    return _clients.Count;
            }
        }

        public bool IsRunning => _running;

        /// <summary>开始监听。端口被占用（例如旧核心仍在运行）时返回 false。</summary>
        public bool Start()
        {
            if (_running) return true;

            try
            {
                IPAddress address = _host == "localhost"
                    ? IPAddress.Loopback
                    : IPAddress.Parse(_host);
                // 注意：Windows 上 SO_REUSEADDR 允许重复绑定同一端口，
                // 会让第二个实例「假装」绑定成功，因此这里刻意不设置它。
                _listener = new TcpListener(address, _port);
                _listener.Start();
            }
            catch (Exception ex)
            {
                Logger.Error("Network", $"Failed to listen on {Endpoint}: {ex.Message}");
                _listener = null;
                return false;
            }

            _running = true;
            _acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "NetworkServerAccept",
            };
            _acceptThread.Start();
            Logger.Info("Network", $"Listening on {Endpoint}.");
            return true;
        }

        public void Stop()
        {
            if (!_running && _listener == null) return;
            _running = false;

            try { _listener?.Stop(); } catch (Exception) { }
            _listener = null;

            List<ClientConnection> snapshot;
            lock (_clientsLock)
            {
                snapshot = new List<ClientConnection>(_clients);
                _clients.Clear();
            }

            foreach (ClientConnection client in snapshot)
                CloseClient(client);

            Logger.Info("Network", "Server stopped.");
        }

        /// <summary>向所有客户端广播一条 JSON 消息（无客户端时静默丢弃）。</summary>
        public void Broadcast(object message)
        {
            if (message == null) return;

            string line;
            try
            {
                line = JsonSerializer.Serialize(message, JsonOptions);
            }
            catch (Exception ex)
            {
                Logger.Error("Network", $"Failed to serialize broadcast: {ex.Message}");
                return;
            }

            BroadcastRaw(line);
        }

        private void BroadcastRaw(string line)
        {
            List<ClientConnection> snapshot;
            lock (_clientsLock)
            {
                if (_clients.Count == 0) return;
                snapshot = new List<ClientConnection>(_clients);
            }

            foreach (ClientConnection client in snapshot)
                SendLine(client, line);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient tcp;
                try
                {
                    tcp = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    // Stop() 会中断 Accept，正常退出
                    break;
                }

                if (!_running)
                {
                    try { tcp.Close(); } catch (Exception) { }
                    break;
                }

                tcp.NoDelay = true;
                var client = new ClientConnection
                {
                    Tcp = tcp,
                    Stream = tcp.GetStream(),
                    Remote = SafeRemote(tcp),
                };

                lock (_clientsLock)
                    _clients.Add(client);

                Logger.Info("Network", $"Client connected: {client.Remote}.");
                ClientCountChanged?.Invoke(ClientCount);

                var thread = new Thread(() => ClientLoop(client))
                {
                    IsBackground = true,
                    Name = "NetworkServerClient",
                };
                thread.Start();
            }
        }

        private static string SafeRemote(TcpClient tcp)
        {
            try
            {
                return tcp.Client?.RemoteEndPoint?.ToString() ?? "unknown";
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        private void ClientLoop(ClientConnection client)
        {
            var reader = new StreamReader(client.Stream, new UTF8Encoding(false), false);

            try
            {
                string line;
                while (_running && !client.Closed && (line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    object response = ExecuteCommand(line);
                    if (response == null)
                        continue;

                    string payload;
                    try
                    {
                        payload = JsonSerializer.Serialize(response, JsonOptions);
                    }
                    catch (Exception ex)
                    {
                        payload = JsonSerializer.Serialize(
                            new { ok = false, error = "serialize failed: " + ex.Message },
                            JsonOptions);
                    }

                    SendLine(client, payload);
                }
            }
            catch (IOException)
            {
                // 客户端主动断开（含进程被强杀）属于正常情况
                if (_running && !client.Closed)
                    Logger.Info("Network", $"Client {client.Remote} closed the connection.");
            }
            catch (Exception ex)
            {
                if (_running && !client.Closed)
                    Logger.Warn("Network", $"Client {client.Remote} error: {ex.Message}");
            }
            finally
            {
                lock (_clientsLock)
                    _clients.Remove(client);

                CloseClient(client);

                int remaining = ClientCount;
                ClientCountChanged?.Invoke(remaining);
                if (_running)
                    Logger.Info("Network", $"Client disconnected: {client.Remote} (remaining={remaining}).");
            }
        }

        private object ExecuteCommand(string line)
        {
            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(line);
                root = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                Logger.Warn("Network", $"Ignoring malformed command: {ex.Message}");
                return new { ok = false, error = "invalid json" };
            }

            Func<JsonElement, object> handler = CommandHandler;
            if (handler == null)
                return new { ok = false, error = "renderer not ready" };

            try
            {
                return handler(root);
            }
            catch (Exception ex)
            {
                Logger.Error("Network", $"Command failed: {ex.Message}");
                return new { ok = false, error = ex.Message };
            }
        }

        private void SendLine(ClientConnection client, string line)
        {
            if (client == null || client.Closed) return;

            byte[] data = Encoding.UTF8.GetBytes(line + "\n");
            try
            {
                lock (client.WriteLock)
                {
                    NetworkStream stream = client.Stream;
                    if (stream == null) return;
                    stream.Write(data, 0, data.Length);
                    stream.Flush();
                }
            }
            catch (Exception)
            {
                // 写入失败说明连接已断，交给读线程清理
                client.Closed = true;
                try { client.Tcp?.Close(); } catch (Exception) { }
            }
        }

        private static void CloseClient(ClientConnection client)
        {
            if (client == null) return;
            client.Closed = true;
            try { client.Stream?.Close(); } catch (Exception) { }
            try { client.Tcp?.Close(); } catch (Exception) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
