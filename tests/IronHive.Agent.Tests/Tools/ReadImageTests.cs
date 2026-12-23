using System.Text;
using System.Text.Json;
using IronHive.Agent.Context;
using IronHive.Agent.Tools;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Tools;

/// <summary>ReadFile on what is not text: an image is shown where the host allows it and named where it does not; other binaries are refused.</summary>
public sealed class ReadImageTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private readonly string _folder = Directory.CreateTempSubdirectory("read-image-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void Write(string name, byte[] content) => File.WriteAllBytes(Path.Combine(_folder, name), content);

    private async Task<object?> Read(string path, Func<bool>? readsImages, FileToolOptions? options = null)
    {
        var tool = BuiltInTools.GetAll(_folder, options ?? new FileToolOptions { ReadsImages = readsImages }).OfType<AIFunction>().Single(t => t.Name == "ReadFile");
        return await tool.InvokeAsync(new AIFunctionArguments { ["path"] = path }, Token);
    }

    [Fact]
    public async Task WhereImagesCanBeShown_TheResultIsTheImage()
    {
        Write("shot.png", Png);

        var result = Assert.IsAssignableFrom<IEnumerable<AIContent>>(await Read("shot.png", () => true)).ToList();

        var image = Assert.Single(result.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Png, image.Data.ToArray());
        Assert.Contains("shot.png", ToolResultText.Of(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task WhereTheyCannot_TheCallFails_SayingItIsAnImage(bool? answer)
    {
        Write("shot.png", Png);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("shot.png", answer is { } a ? () => a : null));

        Assert.Contains("is an image (image/png", error.Message);
    }

    [Fact]
    public async Task TheAnswer_IsAskedAtEachCall()
    {
        Write("shot.png", Png);
        var shown = false;
        var tool = BuiltInTools.GetAll(_folder, new FileToolOptions { ReadsImages = () => shown }).OfType<AIFunction>().Single(t => t.Name == "ReadFile");
        var arguments = new AIFunctionArguments { ["path"] = "shot.png" };

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await tool.InvokeAsync(arguments, Token));
        shown = true;

        Assert.IsAssignableFrom<IEnumerable<AIContent>>(await tool.InvokeAsync(arguments, Token));
    }

    [Fact]
    public async Task TheBytesDecide_NotTheName()
    {
        Write("notes.png", "only text"u8.ToArray());
        Write("photo.txt", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0]);

        Assert.Equal("only text", (await Read("notes.png", () => true))!.ToString());
        Assert.Equal("image/jpeg", Assert.IsAssignableFrom<IEnumerable<AIContent>>(await Read("photo.txt", () => true)).OfType<DataContent>().Single().MediaType);
    }

    [Fact]
    public async Task ATooLargeImage_IsRefusedWithTheLimit()
    {
        Write("big.png", [.. Png, .. new byte[4 * 1024 * 1024]]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("big.png", () => true));

        Assert.Contains("3840KB", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASmallBinaryFile_IsNotReadAsText(bool readsImages)
    {
        Write("data.bin", [1, 2, 0, 3, 4]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("data.bin", () => readsImages));

        Assert.Contains("Not a text file", error.Message);
    }

    [Fact]
    public async Task Utf16Text_IsStillText()
    {
        Write("utf16.txt", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("héllo")]);

        Assert.Equal("héllo", (await Read("utf16.txt", () => true))!.ToString());
    }

    [Fact]
    public async Task Text_ComesBackTheSame_WithImagesOnOrOff()
    {
        Write("a.txt", "line \"1\"\nline 2"u8.ToArray());

        var on = Assert.IsType<JsonElement>(await Read("a.txt", () => true));
        var off = Assert.IsType<JsonElement>(await Read("a.txt", null));

        Assert.Equal(off.GetRawText(), on.GetRawText());
    }

    [Fact]
    public async Task AnImageOutsideTheAllowedRoots_IsRefused()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(outside, Png);
        try
        {
            var result = await Read(outside, null, new FileToolOptions { ReadsImages = () => true, AllowedRoots = ["."] });
            Assert.Contains("outside the directories", result!.ToString());
        }
        finally
        {
            File.Delete(outside);
        }
    }
}
