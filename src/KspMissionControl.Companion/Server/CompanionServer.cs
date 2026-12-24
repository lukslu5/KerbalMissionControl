using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace KspMissionControl.Companion.Server;

public sealed class CompanionServer : IAsyncDisposable, IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ChatterDirector _director;
    private readonly int _port;
    private readonly Action _onShutdownRequested;
    private readonly Action<string> _log;

    private WebApplication? _app;
    private int _shutdownSignaled;
    private int _stopped;

    public CompanionServer(
        ChatterDirector director,
        int port,
        Action onShutdownRequested,
        Action<string>? log = null)
    {
        _director = director ?? throw new ArgumentNullException(nameof(director));
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }

        _port = port;
        _onShutdownRequested = onShutdownRequested ?? throw new ArgumentNullException(nameof(onShutdownRequested));
        _log = log ?? (_ => { });
    }

    public int Port => _port;
    public string BaseUrl => $"http://127.0.0.1:{_port}";
    public bool IsRunning => _app != null && Volatile.Read(ref _stopped) == 0;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app != null)
        {
            throw new InvalidOperationException("CompanionServer has already been started.");
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>()
        });

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, _port);
        });

        WebApplication app = builder.Build();

        app.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex)
            {
                if (!context.Response.HasStarted)
                {
                    await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
                }
            }
            catch (JsonException ex)
            {
                if (!context.Response.HasStarted)
                {
                    await WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"Invalid JSON payload: {ex.Message}").ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log($"[Server] Unhandled request error for {context.Request.Method} {context.Request.Path}: {ex.Message}");
                if (!context.Response.HasStarted)
                {
                    await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Request could not be processed.").ConfigureAwait(false);
                }
            }
        });

        app.MapGet("/health", async context =>
        {
            HealthStatus health = _director.GetHealthStatus();
            await WriteJsonAsync(context, StatusCodes.Status200OK, health).ConfigureAwait(false);
        });

        app.MapPost("/telemetry", async context =>
        {
            (TelemetrySnapshot? snapshot, int? errStatus, string? errMsg) =
                await ReadJsonBodyAsync<TelemetrySnapshot>(context, allowEmpty: false).ConfigureAwait(false);

            if (errStatus.HasValue || snapshot == null)
            {
                await WriteErrorAsync(
                    context,
                    errStatus ?? StatusCodes.Status400BadRequest,
                    errMsg ?? "Telemetry payload is required.").ConfigureAwait(false);
                return;
            }

            if (!ValidateTelemetryNumbers(snapshot, out string? validationError))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, validationError!).ConfigureAwait(false);
                return;
            }

            _director.UpdateTelemetry(snapshot);
            await WriteJsonAsync(context, StatusCodes.Status200OK, new { status = "ok" }).ConfigureAwait(false);
        });

        app.MapPost("/event", async context =>
        {
            (FlightEventRequest? req, int? errStatus, string? errMsg) =
                await ReadJsonBodyAsync<FlightEventRequest>(context, allowEmpty: false).ConfigureAwait(false);

            if (errStatus.HasValue || req == null)
            {
                await WriteErrorAsync(
                    context,
                    errStatus ?? StatusCodes.Status400BadRequest,
                    errMsg ?? "Event payload is required.").ConfigureAwait(false);
                return;
            }

            if (req.TelemetrySnapshot != null && !ValidateTelemetryNumbers(req.TelemetrySnapshot, out string? validationError))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, validationError!).ConfigureAwait(false);
                return;
            }

            bool accepted = _director.EnqueueEvent(req);
            await WriteJsonAsync(context, StatusCodes.Status202Accepted, new { accepted }).ConfigureAwait(false);
        });

        app.MapGet("/chatter/poll", async context =>
        {
            long afterId = 0;
            if (context.Request.Query.TryGetValue("afterId", out var rawValues))
            {
                string? raw = rawValues.ToString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out afterId))
                    {
                        await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid afterId query parameter.").ConfigureAwait(false);
                        return;
                    }
                }
            }

            if (afterId < 0)
            {
                afterId = 0;
            }

            ChatterPollResponse poll = _director.GetChatterSince(afterId);
            await WriteJsonAsync(context, StatusCodes.Status200OK, poll).ConfigureAwait(false);
        });

        app.MapPost("/config", async context =>
        {
            (CompanionConfigUpdate? update, int? errStatus, string? errMsg) =
                await ReadJsonBodyAsync<CompanionConfigUpdate>(context, allowEmpty: false).ConfigureAwait(false);

            if (errStatus.HasValue || update == null)
            {
                await WriteErrorAsync(
                    context,
                    errStatus ?? StatusCodes.Status400BadRequest,
                    errMsg ?? "Config payload is required.").ConfigureAwait(false);
                return;
            }

            _director.ApplyConfig(update);
            await WriteJsonAsync(context, StatusCodes.Status200OK, new { status = "ok" }).ConfigureAwait(false);
        });

        app.MapPost("/shutdown", async context =>
        {
            if (context.Request.ContentLength is > 0 || HasNonEmptyContentType(context.Request))
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                string body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    if (!IsJsonContentType(context.Request.ContentType, out string? mediaTypeError))
                    {
                        await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, mediaTypeError!).ConfigureAwait(false);
                        return;
                    }

                    try
                    {
                        using JsonDocument _ = JsonDocument.Parse(body);
                    }
                    catch (JsonException ex)
                    {
                        await WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"Invalid JSON payload: {ex.Message}").ConfigureAwait(false);
                        return;
                    }
                }
            }

            context.Response.OnCompleted(() =>
            {
                TriggerShutdownOnce();
                return Task.CompletedTask;
            });

            await WriteJsonAsync(context, StatusCodes.Status200OK, new { status = "shutting_down" }).ConfigureAwait(false);
        });

        app.MapFallback(async context =>
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"Route '{context.Request.Path}' not found.").ConfigureAwait(false);
        });

        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
            _app = app;
            _log($"[Server] Listening on {BaseUrl}");
        }
        catch
        {
            try
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup failure after bind error.
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        WebApplication? app = _app;
        if (app == null)
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await app.StopAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"[Server] StopAsync warning: {ex.Message}");
        }

        try
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"[Server] DisposeAsync warning: {ex.Message}");
        }

        _app = null;
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void TriggerShutdownOnce()
    {
        if (Interlocked.Exchange(ref _shutdownSignaled, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _onShutdownRequested();
                }
                catch (Exception ex)
                {
                    _log($"[Server] Shutdown callback error: {ex.Message}");
                }
            });
        }
    }

    private static bool HasNonEmptyContentType(HttpRequest request)
    {
        return !string.IsNullOrWhiteSpace(request.ContentType);
    }

    private static bool IsJsonContentType(string? contentType, out string? error)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            error = null;
            return true;
        }

        string mediaType = contentType.Split(';', 2)[0].Trim();
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
        {
            error = null;
            return true;
        }

        error = $"Unsupported Content-Type '{mediaType}'. Expected 'application/json'.";
        return false;
    }

    private static async Task<(T? Value, int? ErrorStatus, string? ErrorMessage)> ReadJsonBodyAsync<T>(
        HttpContext context,
        bool allowEmpty) where T : class
    {
        if (!IsJsonContentType(context.Request.ContentType, out string? mediaTypeError))
        {
            return (null, StatusCodes.Status415UnsupportedMediaType, mediaTypeError);
        }

        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(body))
        {
            return allowEmpty
                ? (null, null, null)
                : (null, StatusCodes.Status400BadRequest, "Request body must not be empty.");
        }

        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(body, JsonOptions);
            if (parsed == null)
            {
                return (null, StatusCodes.Status400BadRequest, "JSON payload deserialized to null.");
            }

            return (parsed, null, null);
        }
        catch (JsonException ex)
        {
            return (null, StatusCodes.Status400BadRequest, $"Malformed JSON payload: {ex.Message}");
        }
    }

    private static bool ValidateTelemetryNumbers(TelemetrySnapshot s, out string? error)
    {
        if (!double.IsFinite(s.AltitudeM) ||
            !double.IsFinite(s.SpeedMps) ||
            !double.IsFinite(s.OrbitalSpeedMps) ||
            !double.IsFinite(s.GeeForce) ||
            !double.IsFinite(s.DynamicPressureKpa) ||
            !double.IsFinite(s.FuelFraction) ||
            !double.IsFinite(s.SignalStrength) ||
            !float.IsFinite(s.MasterVolume) ||
            !float.IsFinite(s.VoiceVolume))
        {
            error = "Telemetry numeric fields must be finite numbers.";
            return false;
        }

        error = null;
        return true;
    }

    private static Task WriteJsonAsync<T>(HttpContext context, int statusCode, T payload)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(json, Encoding.UTF8, context.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        return WriteJsonAsync(context, statusCode, new { error = message });
    }
}
