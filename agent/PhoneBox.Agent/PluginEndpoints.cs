using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>HTTP routes for local plugin install/management and GitHub widget catalog download.</summary>
internal static class PluginEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // Local-only management routes (/api/plugins/* stays off Lan.AllowedOverLan).
        app.MapGet("/api/plugins", (PluginService plugins) => Results.Json(plugins.GetOverview()));
        app.MapPost("/api/plugins/rescan", (PluginService plugins) =>
        {
            plugins.ReloadPluginsFromDisk();
            return Results.Json(plugins.GetOverview());
        });
        app.MapPost("/api/plugins/install", async (HttpRequest req, PluginService plugins, CancellationToken ct) =>
        {
            if (req.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { } lim)
                lim.MaxRequestBodySize = PluginService.MaxZipBytes + 128 * 1024;
            string? err;
            if (req.HasFormContentType)
            {
                var form = await req.ReadFormAsync(ct);
                var file = form.Files.FirstOrDefault();
                if (file is null) return Results.BadRequest(new { error = "plugin .zip file is required" });
                if (file.Length > PluginService.MaxZipBytes) return Results.BadRequest(new { error = "plugin archive exceeds the 8 MB limit" });
                await using var stream = file.OpenReadStream();
                err = await plugins.InstallFromZipAsync(stream, ct);
            }
            else if (req.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                PluginInstallPathRequest? body;
                try { body = await req.ReadFromJsonAsync<PluginInstallPathRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct); }
                catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON payload" }); }
                err = await plugins.InstallFromPathAsync(body?.Path, ct);
            }
            else if (req.ContentType?.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase) == true
                || req.ContentType?.StartsWith("application/x-zip", StringComparison.OrdinalIgnoreCase) == true
                || req.ContentType?.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                err = await plugins.InstallFromZipAsync(req.Body, ct);
            }
            else
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }
            return err is null ? Results.Json(new { ok = true, overview = plugins.GetOverview() }) : Results.BadRequest(new { error = err });
        });
        app.MapPost("/api/plugins/{id}/toggle", async (string id, HttpRequest req, PluginService plugins, CancellationToken ct) =>
        {
            PluginToggleRequest? body;
            try { body = await req.ReadFromJsonAsync<PluginToggleRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct); }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON payload" }); }
            if (body is null) return Results.BadRequest(new { error = "enabled flag is required" });
            var err = await plugins.SetEnabledAsync(id, body.Enabled, body.ApprovedPermissions, body.ApproveChanges);
            return err is null ? Results.Json(new { ok = true, overview = plugins.GetOverview() }) : Results.BadRequest(new { error = err });
        });
        app.MapPut("/api/plugins/{id}/settings", async (string id, HttpRequest req, PluginService plugins, CancellationToken ct) =>
        {
            PluginSettingsRequest? body;
            try { body = await req.ReadFromJsonAsync<PluginSettingsRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct); }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON payload" }); }
            var err = await plugins.SaveSettingsAsync(id, body?.Settings);
            return err is null ? Results.Json(new { ok = true, overview = plugins.GetOverview() }) : Results.BadRequest(new { error = err });
        });
        app.MapDelete("/api/plugins/{id}", async (string id, PluginService plugins) =>
        {
            var err = await plugins.UninstallAsync(id);
            return err is null ? Results.Json(new { ok = true, overview = plugins.GetOverview() }) : Results.BadRequest(new { error = err });
        });

        // GitHub catalog under <repo>/widget (default G-Tech-marksman/phonebox).
        app.MapGet("/api/plugins/catalog", async (ConfigStore cfg, PluginGitHubCatalog catalog, CancellationToken ct) =>
        {
            var (items, error) = await catalog.ListAsync(cfg.Get().Updates, ct);
            return error is null
                ? Results.Json(new { ok = true, repo = catalog.Repo(cfg.Get().Updates), path = "widget", items })
                : Results.BadRequest(new { error });
        });
        app.MapPost("/api/plugins/install-github", async (HttpRequest req, ConfigStore cfg, PluginService plugins, PluginGitHubCatalog catalog, CancellationToken ct) =>
        {
            PluginGitHubInstallRequest? body;
            try { body = await req.ReadFromJsonAsync<PluginGitHubInstallRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct); }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON payload" }); }
            if (string.IsNullOrWhiteSpace(body?.Id)) return Results.BadRequest(new { error = "plugin id is required" });
            var (stream, error) = await catalog.DownloadZipAsync(cfg.Get().Updates, body.Id.Trim(), ct);
            if (error is not null || stream is null) return Results.BadRequest(new { error = error ?? "download failed" });
            await using (stream)
            {
                var err = await plugins.InstallFromZipAsync(stream, ct);
                return err is null
                    ? Results.Json(new { ok = true, overview = plugins.GetOverview() })
                    : Results.BadRequest(new { error = err });
            }
        });

        // Read-only panel widget state route (/api/plugin/{id}/state).
        app.MapGet("/api/plugin/{id}/state", (string id, string? page, string? widget, HttpRequest req, PluginService plugins) =>
        {
            if (string.IsNullOrWhiteSpace(page) || string.IsNullOrWhiteSpace(widget))
                return Results.Json(new { ok = false, status = "not_found", error = "Widget not found in settings" });
            return Results.Json(plugins.GetWidgetState(id, page, widget, req.Headers["X-PhoneBox-Device"].ToString()));
        });
    }
}

public sealed record PluginGitHubInstallRequest(string? Id);
