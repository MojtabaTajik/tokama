using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Tokama.Tests.Features.Saves;

/// <summary>
/// The one file of the extension that cannot be read: it is the one that <c>extension/README.md</c> names, built by
/// <c>.github/scripts/build-recognizer.sh</c>.
/// </summary>
public sealed class ExtensionRecognizerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_packed_recognizer_is_the_one_whose_hash_the_README_gives()
    {
        var wasm = await File.ReadAllBytesAsync(ExtensionFiles.Path("recognizer/tinyasr.wasm"), Ct);
        var readme = await File.ReadAllTextAsync(ExtensionFiles.Path("README.md"), Ct);

        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(wasm)), readme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_model_file_has_its_size_and_hash_and_one_commit()
    {
        var models = await File.ReadAllTextAsync(ExtensionFiles.Path("recognizer/models.js"), Ct);

        Assert.Equal(4, Regex.Count(models, @"'[a-z0-9_.-]+\.gz': \[[0-9]+, '[0-9a-f]{64}'\]"));
        Assert.Matches("https://huggingface.co/TelegramMessenger/TinyASR/resolve/[0-9a-f]{40}/models/", models);
    }
}
