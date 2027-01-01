using System.Text.Json;

namespace Tokama.Tests.Features.Saves;

/// <summary>What the extension may do. A new permission, host or entry needs a decision, and then this test.</summary>
public sealed class ExtensionManifestTests
{
    [Fact]
    public void The_manifest_asks_for_nothing_beyond_the_list()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(ExtensionFiles.Path("manifest.json")));
        var root = manifest.RootElement;

        // Every key: background, content_scripts, externally_connectable and the like each widen what it can do.
        Assert.Equal(
            [
                "action", "background", "content_security_policy", "description", "icons", "manifest_version", "name",
                "optional_host_permissions", "options_ui", "permissions", "version",
            ],
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        // offscreen: the hidden document that transcribes an episode. background.js keeps the list of them.
        Assert.Equal(["activeTab", "offscreen", "scripting", "storage"], Strings(root.GetProperty("permissions")));
        // WebAssembly from the extension's own files, and no other loosening.
        Assert.Equal(
            "script-src 'self' 'wasm-unsafe-eval'; object-src 'self'",
            root.GetProperty("content_security_policy").GetProperty("extension_pages").GetString());
        // Nothing is granted at install. These are what may be asked for: one address at a time, when the reader connects.
        Assert.Equal(["http://*/*", "https://*/*"], Strings(root.GetProperty("optional_host_permissions")));

        // Chrome refuses a folder whose manifest names a file that is not there.
        var named = root.GetProperty("icons").EnumerateObject().Select(p => p.Value.GetString()!)
            .Append(root.GetProperty("action").GetProperty("default_popup").GetString()!)
            .Append(root.GetProperty("options_ui").GetProperty("page").GetString()!)
            .Append(root.GetProperty("background").GetProperty("service_worker").GetString()!);
        Assert.All(named, file => Assert.True(File.Exists(ExtensionFiles.Path(file)), file));
    }

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];
}
