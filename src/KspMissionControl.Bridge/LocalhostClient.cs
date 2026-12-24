using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Contracts;
using UnityEngine;

namespace KspMissionControl.Bridge
{
    public sealed class LocalhostClient : IDisposable
    {
        private const int DefaultRequestTimeoutMs = 2500;
        private const int TelemetryTimeoutMs = 1500;
        private const int ShutdownTimeoutMs = 1500;
        private const int StartupWarmupGraceMs = 15000;

        private readonly string _baseUrl;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _telemetryGate = new object();
        private readonly System.Diagnostics.Stopwatch _startupTimer = System.Diagnostics.Stopwatch.StartNew();
        private int _telemetryInFlight;
        private int _pollInFlight;
        private int _healthInFlight;
        private int _consecutiveFailures;
        private int _hasConnectedOnce;
        private int _loggedFailureCount;
        private int _loggedFirstTelemetry;
        private volatile bool _disposed;

        public LocalhostClient(int port)
        {
            _baseUrl = string.Format("http://127.0.0.1:{0}", port);
        }

        public string BaseUrl
        {
            get { return _baseUrl; }
        }

        public bool IsCompanionReachable
        {
            get { return Volatile.Read(ref _consecutiveFailures) < 3; }
        }

        public void RequestHealthAsync(Action<HealthStatus> onSuccess)
        {
            if (_disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _healthInFlight, 1, 0) != 0)
            {
                return;
            }

            CancellationToken token = _cts.Token;
            Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    string json = SendGet("/health", DefaultRequestTimeoutMs);
                    HealthStatus status = BridgeJsonSerializer.Deserialize<HealthStatus>(json);
                    if (status != null)
                    {
                        Interlocked.Exchange(ref _hasConnectedOnce, 1);
                        Interlocked.Exchange(ref _consecutiveFailures, 0);
                        if (onSuccess != null)
                        {
                            onSuccess(status);
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure("GET /health", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _healthInFlight, 0);
                }
            }, token);
        }

        public void PostTelemetryAsync(TelemetrySnapshot snapshot)
        {
            if (snapshot == null || _disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _telemetryInFlight, 1, 0) != 0)
            {
                return;
            }

            TelemetrySnapshot sanitized = BridgeJsonSerializer.SanitizeTelemetry(snapshot);
            CancellationToken token = _cts.Token;

            Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    lock (_telemetryGate)
                    {
                        string payload = BridgeJsonSerializer.Serialize(sanitized);
                        SendPost("/telemetry", payload, TelemetryTimeoutMs);
                        Interlocked.Exchange(ref _hasConnectedOnce, 1);
                        Interlocked.Exchange(ref _consecutiveFailures, 0);
                        if (Interlocked.Exchange(ref _loggedFirstTelemetry, 1) == 0)
                        {
                            Debug.Log("[KspMissionControl] Initial telemetry heartbeat acknowledged by Companion.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure("POST /telemetry", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _telemetryInFlight, 0);
                }
            }, token);
        }

        public void PostEventAsync(FlightEventRequest request)
        {
            if (request == null || _disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            if (request.TelemetrySnapshot != null)
            {
                request.TelemetrySnapshot = BridgeJsonSerializer.SanitizeTelemetry(request.TelemetrySnapshot);
            }

            CancellationToken token = _cts.Token;
            Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    string payload = BridgeJsonSerializer.Serialize(request);
                    SendPost("/event", payload, DefaultRequestTimeoutMs);
                    Interlocked.Exchange(ref _hasConnectedOnce, 1);
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                }
                catch (Exception ex)
                {
                    RecordFailure("POST /event", ex);
                }
            }, token);
        }

        public void PollChatterAsync(long afterId, Action<ChatterPollResponse> onSuccess)
        {
            if (_disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
            {
                return;
            }

            CancellationToken token = _cts.Token;
            string path = string.Format("/chatter/poll?afterId={0}", afterId < 0 ? 0 : afterId);

            Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    string json = SendGet(path, DefaultRequestTimeoutMs);
                    ChatterPollResponse poll = BridgeJsonSerializer.Deserialize<ChatterPollResponse>(json);
                    if (poll != null)
                    {
                        Interlocked.Exchange(ref _hasConnectedOnce, 1);
                        Interlocked.Exchange(ref _consecutiveFailures, 0);
                        if (onSuccess != null)
                        {
                            onSuccess(poll);
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure("GET /chatter/poll", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _pollInFlight, 0);
                }
            }, token);
        }

        public void PostConfigAsync(CompanionConfigUpdate update)
        {
            if (update == null || _disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            CancellationToken token = _cts.Token;
            Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    string payload = BridgeJsonSerializer.Serialize(update);
                    SendPost("/config", payload, DefaultRequestTimeoutMs);
                    Interlocked.Exchange(ref _hasConnectedOnce, 1);
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                }
                catch (Exception ex)
                {
                    RecordFailure("POST /config", ex);
                }
            }, token);
        }

        public bool PostShutdown()
        {
            try
            {
                SendPost("/shutdown", "{}", ShutdownTimeoutMs);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[KspMissionControl] POST /shutdown warning: " + ex.Message);
                return false;
            }
        }

        private string SendGet(string relativePath, int timeoutMs)
        {
            HttpWebRequest request = CreateRequest(relativePath, "GET", timeoutMs);
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            {
                if (stream == null)
                {
                    return string.Empty;
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        private string SendPost(string relativePath, string jsonBody, int timeoutMs)
        {
            HttpWebRequest request = CreateRequest(relativePath, "POST", timeoutMs);
            request.ContentType = "application/json; charset=utf-8";
            byte[] bytes = Encoding.UTF8.GetBytes(jsonBody ?? "{}");
            request.ContentLength = bytes.Length;

            using (Stream reqStream = request.GetRequestStream())
            {
                reqStream.Write(bytes, 0, bytes.Length);
            }

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream respStream = response.GetResponseStream())
            {
                if (respStream == null)
                {
                    return string.Empty;
                }

                using (var reader = new StreamReader(respStream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        private HttpWebRequest CreateRequest(string relativePath, string method, int timeoutMs)
        {
            HttpWebRequest request = WebRequest.CreateHttp(_baseUrl + relativePath);
            request.Method = method;
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.KeepAlive = false;
            request.Proxy = null;
            return request;
        }

        private void RecordFailure(string operation, Exception ex)
        {
            int count = Interlocked.Increment(ref _consecutiveFailures);
            if (Volatile.Read(ref _hasConnectedOnce) == 0 &&
                _startupTimer.ElapsedMilliseconds < StartupWarmupGraceMs &&
                IsStartupTransientFailure(ex))
            {
                return;
            }

            int warnCount = Interlocked.Increment(ref _loggedFailureCount);
            if (warnCount == 1 || warnCount % 10 == 0)
            {
                Debug.LogWarning(string.Format(
                    "[KspMissionControl] {0} failed (#{1}): {2}",
                    operation,
                    count,
                    ex.Message));
            }
        }

        private static bool IsStartupTransientFailure(Exception ex)
        {
            if (ex is TimeoutException)
            {
                return true;
            }

            WebException webEx = ex as WebException;
            if (webEx != null)
            {
                return webEx.Status == WebExceptionStatus.ConnectFailure ||
                       webEx.Status == WebExceptionStatus.Timeout;
            }

            return false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // Ignore cancellation disposal race.
            }
            _cts.Dispose();
        }
    }
}
