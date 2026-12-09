using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Adds the button script to Jellyfin's web client by asking the File Transformation plugin (the one
/// Home Screen Sections needs) to patch index.html as it's served. Nothing on disk changes. Without
/// File Transformation the script can still be loaded with JavaScript Injector (see the settings page).
/// </summary>
public sealed class WebInjectionService : IHostedService
{
    private static readonly Guid TransformationId = Guid.Parse("5e0b8a51-3c2f-4d8e-9a1b-7f6c2d4e8b90");

    private readonly ILogger<WebInjectionService> _log;
    private CancellationTokenSource? _cts;

    public WebInjectionService(ILogger<WebInjectionService> log)
    {
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => RegisterLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task RegisterLoopAsync(CancellationToken ct)
    {
        for (int i = 0; i < 12 && !ct.IsCancellationRequested; i++)
        {
            try
            {
                if (TryRegister())
                {
                    _log.LogInformation("AIO Stream: button script registered with File Transformation.");
                    return;
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "AIO Stream: registering with File Transformation failed; use the JavaScript Injector snippet instead.");
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        _log.LogInformation("AIO Stream: File Transformation isn't installed; load the button with JavaScript Injector (see the plugin settings).");
    }

    private static bool TryRegister()
    {
        Assembly? ft = AssemblyLoadContext.All
            .SelectMany(c => c.Assemblies)
            .FirstOrDefault(a => a.FullName?.Contains(".FileTransformation", StringComparison.Ordinal) ?? false);
        MethodInfo? register = ft?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")?.GetMethod("RegisterTransformation");
        if (register == null)
        {
            return false;
        }

        string json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["id"] = TransformationId.ToString(),
            // Exactly "index.html", the key other plugins use: File Transformation looks a path up by that
            // key first and tries patterns as regexes only when nothing has it, so an anchored pattern
            // would never run next to them. As a regex it also catches chunks such as
            // "user-playback-index-html.<hash>.chunk.js"; Inject leaves anything without </body> alone.
            ["fileNamePattern"] = "index.html",
            ["callbackAssembly"] = typeof(WebInjectionService).Assembly.FullName!,
            ["callbackClass"] = typeof(IndexTransform).FullName!,
            ["callbackMethod"] = nameof(IndexTransform.Inject),
        });

        // RegisterTransformation takes a Newtonsoft JObject; build it from the parameter's own type so
        // it comes from the same Newtonsoft.Json that File Transformation loaded.
        Type jobject = register.GetParameters()[0].ParameterType;
        object? payload = jobject.GetMethod("Parse", [typeof(string)])?.Invoke(null, [json]);
        if (payload == null)
        {
            return false;
        }

        register.Invoke(null, [payload]);
        return true;
    }
}

/// <summary>File Transformation hands index.html to <see cref="Inject"/> as { "contents": "…" }.</summary>
public class TransformPayload
{
    public string? Contents { get; set; }
}

public static class IndexTransform
{
    public const string Marker = "AioStream/Button.js";

    public static string Inject(TransformPayload payload)
    {
        string html = payload.Contents ?? string.Empty;
        int at = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);

        // Only ever the page itself: anything without a </body> (a script the pattern caught) stays as it is.
        if (!Plugin.Settings.InjectButton || at < 0 || html.Contains(Marker, StringComparison.Ordinal))
        {
            return html;
        }

        // Relative to /web/, so it works behind a base URL too.
        const string Tag = "<script src=\"../" + Marker + "\" defer></script>";
        return html.Insert(at, Tag);
    }
}
