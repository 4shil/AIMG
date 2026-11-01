#pragma warning disable CS0436

using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Beutl.Configuration;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

namespace Beutl.Services;

internal class Telemetry : IDisposable
{
    private const int MaxLogFiles = 10;
    private const int MaxUncompressedLogFiles = 5;
    private static readonly KeyValuePair<string, object>[] s_attributes;
    private static readonly string s_version;
    private readonly TracerProvider? _tracerProvider;
    private readonly Lazy<ResourceBuilder> _resourceBuilder;
    internal readonly string _sessionId;
#if !Beutl_PackageTools
    private readonly UsageTelemetry _usageTelemetry;
#endif

    internal const string EndpointVariable = "BEUTL_TELEMETRY_ENDPOINT";

    // AIMG does not send traces or logs to the upstream Beutl collector. BEUTL_TELEMETRY_ENDPOINT
    // can still point them at an OTLP/HTTP collector the operator chooses, such as http://localhost:4318.
    private static readonly string BaseUrl = ResolveBaseUrl(Environment.GetEnvironmentVariable(EndpointVariable));

    static Telemetry()
    {
        static string GetSystemType()
        {
            if (OperatingSystem.IsWindows()) return "windows";
            else if (OperatingSystem.IsLinux()) return "linux";
            else if (OperatingSystem.IsMacOS()) return "macos";
            else return Environment.OSVersion.Platform.ToString();
        }

        var asm = Assembly.GetEntryAssembly()!;
        var att = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(i => i.Key == "NuGetVersion");
        s_version = att?.Value ?? "Unknown";
        s_attributes =
        [
            new("service.version", s_version),
            new("os.type", GetSystemType()),
            new("os.description", Environment.OSVersion.VersionString),
            new("os.name", OperatingSystem.IsLinux() ? LinuxDistro.Id
                : OperatingSystem.IsWindows() ? "Windows"
                : OperatingSystem.IsMacOS() ? "Mac OS X"
                : "Unknown"),
        ];
    }

    private readonly TelemetryConfig _configuration;

    public Telemetry(TelemetryConfig configuration, string? sessionId = null)
    {
        _configuration = configuration;
        _sessionId = sessionId ?? Guid.NewGuid().ToString();
        _resourceBuilder = new(() =>
        {
            return ResourceBuilder.CreateDefault()
                .AddService("AIMG", serviceVersion: s_version, serviceInstanceId: _sessionId)
                .AddAttributes(s_attributes);
        });
        _tracerProvider = CreateTracer();

        SetupLogger();
#if !Beutl_PackageTools
        UsageTelemetry.Current = _usageTelemetry = new(_configuration);
#endif
    }

    public static ActivitySource Applilcation { get; } = new("Beutl.Application", s_version);

    // The names of the ActivitySources the tracer listens to under the given consent.
    internal static List<string> GetActivitySourceNames(TelemetryConfig t)
    {
        var list = new List<string>(4);
        bool configured = IsConsentConfigured(t);
        if (configured && t.Beutl_Application.Value == true)
            list.Add("Beutl.Application");

        if (configured && t.Beutl_PackageManagement.Value == true)
            list.Add(Api.Services.PackageManagementActivitySource.Name);

        if (configured && t.Beutl_Api_Client.Value == true)
            list.Add("Beutl.Api.Client");
#if !Beutl_PackageTools
        // Keep the usage listener installed so consent can change without a restart.
        // UsageTelemetry itself never records without current application consent.
        list.Add(UsageTelemetry.SourceName);
#endif
        return list;
    }

    private TracerProvider? CreateTracer()
    {
        List<string> list = GetActivitySourceNames(_configuration);
        if (list.Count == 0 || string.IsNullOrEmpty(BaseUrl))
        {
            return null;
        }
        else
        {
            return Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(_resourceBuilder.Value)
#if !Beutl_PackageTools
                .SetSampler(new UsageSampler(_configuration))
#endif
                .AddProcessor(new AddVersionActivityProcessor())
                .AddProcessor(new RemoveSensitiveDataProcessor())
                .AddSource([.. list])
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{BaseUrl}/v1/traces");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                })
                .Build();
        }
    }

    // A value that is not an absolute http or https URL is ignored, so a mistyped variable cannot stop the app
    // from starting. So is a query or fragment, since the exporter paths are appended to the URL.
    // An unset or invalid value leaves export off. AIMG has no collector of its own.
    internal static string ResolveBaseUrl(string? configured)
    {
        return Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out Uri? uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
               && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri.AbsoluteUri.TrimEnd('/')
            : "";
    }

    public static Activity? StartActivity([CallerMemberName] string name = "",
        ActivityKind kind = ActivityKind.Internal)
    {
        return Applilcation.StartActivity(name, kind);
    }

    internal static bool IsConsentConfigured(TelemetryConfig config)
    {
        return config.Beutl_Api_Client.Value.HasValue
            && config.Beutl_Application.Value.HasValue
            && config.Beutl_PackageManagement.Value.HasValue
            && config.Beutl_Logging.Value.HasValue;
    }

    public void Dispose()
    {
#if !Beutl_PackageTools
        _usageTelemetry.Dispose();
#endif
        _tracerProvider?.Dispose();
        Logging.Log.LoggerFactory.Dispose();
    }

#if !Beutl_PackageTools
    private sealed class UsageSampler(TelemetryConfig configuration) : Sampler
    {
        private readonly ParentBasedSampler _default = new(new AlwaysOnSampler());

        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
        {
            if (samplingParameters.Name == "Usage.Summary")
                return new SamplingResult(UsageTelemetry.HasConsent(configuration)
                    ? SamplingDecision.RecordAndSample : SamplingDecision.Drop);
            return _default.ShouldSample(samplingParameters);
        }
    }
#endif

    private void SetupLogger()
    {
        string timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        int pid = Environment.ProcessId;

        string logDir = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "log");
        string logFile = Path.Combine(logDir, $"log{timestamp}-{pid}.txt");
        const string OutputTemplate =
            "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext:l}] {Message:lj}{NewLine}{Exception}";
        LoggerConfiguration config = new LoggerConfiguration()
            .Enrich.FromLogContext()
            .MinimumLevel.Verbose();

#if DEBUG && !Beutl_PackageTools
        config = config
            .WriteTo.Debug(outputTemplate: OutputTemplate, restrictedToMinimumLevel: LogEventLevel.Verbose);
#endif
        config = config
            .WriteTo.Async(b => b.File(logFile, outputTemplate: OutputTemplate, restrictedToMinimumLevel: LogEventLevel.Information));

        Log.Logger = config.CreateLogger();

        Logging.Log.LoggerFactory = LoggerFactory.Create(builder =>
        {
            // Serilogへ行くログはデフォルトでTrace以上
            builder.AddSerilog(Log.Logger, true);

            TelemetryConfig telemetryConfig = _configuration;
            if (IsConsentConfigured(telemetryConfig) && telemetryConfig.Beutl_Logging.Value == true
                && !string.IsNullOrEmpty(BaseUrl))
            {
                builder.SetMinimumLevel(LogLevel.Information);
                builder.AddOpenTelemetry(o =>
                {
                    o.SetResourceBuilder(_resourceBuilder.Value);
                    o.AddProcessor(new AddVersionLogProcessor());
                    o.AddProcessor(new RemoveSensitiveDataLogProcessor());
                    o.AddOtlpExporter((exporterOptions, _) =>
                    {
                        exporterOptions.Endpoint = new Uri($"{BaseUrl}/v1/logs");
                        exporterOptions.Protocol = OtlpExportProtocol.HttpProtobuf;
                    });
                });
            }
        });
    }

    public static void CompressLogFiles()
    {
        Dispatcher.UIThread.Invoke(async () =>
        {
            Microsoft.Extensions.Logging.ILogger log
                = Logging.Log.LoggerFactory.CreateLogger(typeof(Telemetry));
            var mutex = new Mutex(false, "AIMG.Logging.Compression", out bool createdNew);
            try
            {
                if (createdNew)
                {
                    await Task.Run(() =>
                    {
                        string logDir = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "log");
                        if (Directory.Exists(logDir))
                        {
                            PruneLogDirectory(logDir);
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Exception occurred while compressing logs");
            }
            finally
            {
                mutex.Close();
            }
        });
