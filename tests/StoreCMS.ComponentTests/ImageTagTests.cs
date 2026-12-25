using Microsoft.AspNetCore.Razor.TagHelpers;
using SkiaSharp;
using Treynessen.ImagesManagement;
using Treynessen.TagHelpers;
using Xunit;

namespace StoreCMS.ComponentTests;

[Trait("Category", "Native")]
[Trait("Area", "ImageTag")]
public sealed class ImageTagTests : FileTest
{
    [Theory]
    [InlineData(null, null, null, null, null, "", 320, 160)]
    [InlineData(null, null, 150, null, null, "_150x75", 150, 75)]
    [InlineData(null, null, null, 100, null, "_200x100", 200, 100)]
    [InlineData(null, null, 150, 100, 80, "_150x75_q80", 150, 75)]
    [InlineData(null, null, 900, 600, 0, "_q0", 320, 160)]
    [InlineData(null, null, 900, 600, 100, "_q100", 320, 160)]
    [InlineData(9, null, 0, -1, 101, "", 320, 160)]
    [InlineData(400, 400, null, null, null, "_400x400", 400, 400)]
    [InlineData(640, 640, 320, null, null, "_640x320", 640, 320)]
    [InlineData(null, null, 5, null, null, "_5x2", 5, 2)]
    public void TagKeepsSizingAndUrl(int? width, int? height, int? maxWidth, int? maxHeight, int? quality,
        string suffix, int resultWidth, int resultHeight)
    {
        string original = WriteImage("banners/source.jpg", 320, 160, SKColors.Blue);
        var output = Render(new ImageTagHelper(Env)
        {
            Src = "/missing.png", FullPath = original, Width = width, Height = height,
            MaxWidth = maxWidth, MaxHeight = maxHeight, Quality = quality, Alt = "Дрель", Class = "banner", Style = "display:block"
        });
        Assert.Equal("img", output.TagName);
        string src = Assert.IsType<string>(output.Attributes["src"].Value);
        Assert.Matches(@"^/banners/source" + suffix + @"\.jpg\?v=[0-9A-F]{64}$", src);
        Assert.Equal("Дрель", output.Attributes["alt"].Value);
        Assert.Equal("banner", output.Attributes["class"].Value);
        Assert.Equal("display:block", output.Attributes["style"].Value);
        Assert.Equal("lazy", output.Attributes["loading"].Value);
        Assert.False(output.Attributes.ContainsName("width"));
        Assert.Equal(TagMode.SelfClosing, output.TagMode);
        using var rendered = File.OpenRead(Path.Combine(Root, "Storage", "banners", $"source{suffix}.jpg"));
        Assert.Equal((resultWidth, resultHeight), SkiaImageCodec.ReadDimensions(rendered));
        NoTemporaryFiles();
    }

    [Fact]
    public void DownscaleUsesLinearMipmaps()
    {
        string path = Write("Storage/pattern.png");
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var pattern = new SKBitmap(new SKImageInfo(127, 95, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
        for (int y = 0; y < pattern.Height; y++)
        for (int x = 0; x < pattern.Width; x++)
            pattern.SetPixel(x, y, (x + 2 * y) % 7 < 2 ? SKColors.Black : SKColors.White);
        pattern.SetImmutable();
        using var source = SKImage.FromBitmap(pattern);
        using (var encoded = source.Encode(SKEncodedImageFormat.Png, 100))
        using (var file = File.Create(path))
            encoded.SaveTo(file);

        var tag = Render(new ImageTagHelper(Env) { Src = "/pattern.png", Width = 19, Height = 13 });
        Assert.StartsWith("/pattern_19x13.png?v=", Source(tag));
        using var actual = SKBitmap.Decode(Path.Combine(Root, "Storage/pattern_19x13.png"));
        Assert.Equal((19, 13), (actual.Width, actual.Height));
        Assert.Equal(RenderPixels(new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)), actual.Pixels);
        Assert.False(RenderPixels(new SKSamplingOptions(SKCubicResampler.Mitchell)).SequenceEqual(actual.Pixels));

        SKColor[] RenderPixels(SKSamplingOptions options)
        {
            using var expected = new SKBitmap(new SKImageInfo(19, 13, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
            using var canvas = new SKCanvas(expected);
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(source, new SKRect(0, 0, 19, 13), options);
            canvas.Flush();
            return expected.Pixels;
        }
    }

    [Fact]
    public async Task CacheHitSkipsDecodeAndReplacementInvalidatesUsingContent()
    {
        const string relative = "images/products/42/item.jpg";
        string original = WriteImage(relative, 320, 160, SKColors.Blue);
        string oldSrc = Source(RenderProduct(relative));
        string derived = Path.Combine(Path.GetDirectoryName(original)!, "item_150x75.jpg");
        File.SetLastWriteTimeUtc(derived, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime cachedTime = File.GetLastWriteTimeUtc(derived);
        string rev = Directory.GetFiles(Path.Combine(Root, "App_Data", "image-revisions")).Single();

        using (var firstInput = File.OpenRead(original))
        using (var secondInput = File.OpenRead(original))
        using (SkiaImageCodec.Load(firstInput))
        using (SkiaImageCodec.Load(secondInput))
        {
            // [Комментарий ИИ-агента]: Два занятых слота показывают, что попадание в кеш не вызывает кодек.
            var hit = await Task.Run(() => RenderProduct(relative)).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(oldSrc, Source(hit));
        }
        Assert.Equal(cachedTime, File.GetLastWriteTimeUtc(derived));

        DateTime originalTime = File.GetLastWriteTimeUtc(original);
        WriteImage(relative, 320, 160, SKColors.Red);
        File.SetLastWriteTimeUtc(original, originalTime);
        Assert.NotEqual(oldSrc, Source(RenderProduct(relative)));
        Assert.NotEqual(cachedTime, File.GetLastWriteTimeUtc(derived));
        Assert.True(File.Exists(rev));

        File.Delete(original);
        Assert.Null(RenderProduct(relative).TagName);
        Assert.False(File.Exists(derived));
        Assert.False(File.Exists(rev));
        NoTemporaryFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TruncatedFrameIsRejectedEvenWhenHeaderIsReadable(bool derived)
    {
        string original = WriteImage("source.jpg", 1200, 800, SKColors.Blue);
        using (var stream = new FileStream(original, FileMode.Open, FileAccess.ReadWrite))
            stream.SetLength(stream.Length / 2);
        using (var input = File.OpenRead(original))
            Assert.Equal((1200, 800), SkiaImageCodec.ReadDimensions(input));

        var tag = new ImageTagHelper(Env) { Src = "source.jpg", MaxWidth = derived ? 150 : null };
        Assert.Null(Render(tag).TagName);
        Assert.Empty(Directory.GetFiles(Path.Combine(Root, "Storage"), "source_*.jpg"));
        Assert.False(Directory.Exists(Path.Combine(Root, "App_Data", "image-revisions")));
        NoTemporaryFiles();
    }

    [Fact]
    public void EncodedOrientationAndFormatPolicyArePreserved()
    {
        string jpeg = WriteImage("oriented.jpg", 320, 160, SKColors.Blue);
        byte[] source = File.ReadAllBytes(jpeg);
        byte[] exif = [255, 225, 0, 34, 69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0,
            1, 0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        File.WriteAllBytes(jpeg, [..source.AsSpan(0, 2), ..exif, ..source.AsSpan(2)]);
        string png = Write("Storage/oriented.png");
        using (var input = File.OpenRead(jpeg))
        using (var decoded = SkiaImageCodec.Load(input))
        using (var output = File.Create(png))
            decoded.Save(output, png: true);

        foreach (string format in new[] { "jpg", "png" })
        {
            var output = RenderProduct($"oriented.{format}");
            Assert.Contains($"oriented_150x75.{format}?v=", Source(output));
            using var input = File.OpenRead(Path.Combine(Root, "Storage", $"oriented_150x75.{format}"));
            if (format == "png")
                Assert.Equal(6, PngExifOrientation.Read(input, 0, input.Length));
            else
            {
                using var codec = SKCodec.Create(input);
                Assert.Equal(SKEncodedOrigin.RightTop, codec.EncodedOrigin);
            }
        }

        string gif = Write("Storage/icon.gif");
        File.WriteAllBytes(gif, Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
        Assert.Null(RenderProduct("icon.gif").TagName);
        using (var input = File.OpenRead(gif))
            Assert.Equal((1, 1), SkiaImageCodec.ReadDimensions(input));
    }

    private string WriteImage(string relative, int width, int height, SKColor color)
    {
        string path = Write(Path.Combine("Storage", relative));
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 85);
        using var file = File.Create(path);
        encoded.SaveTo(file);
        return path;
    }

    private TagHelperOutput RenderProduct(string src) =>
        Render(new ImageTagHelper(Env) { Src = "/" + src, MaxWidth = 150 });

    private static string Source(TagHelperOutput output) => Assert.IsType<string>(output.Attributes["src"].Value);

    private static TagHelperOutput Render(ImageTagHelper helper)
    {
        var attributes = new TagHelperAttributeList { { "loading", "lazy" } };
        var context = new TagHelperContext(attributes, new Dictionary<object, object>(), "image-test");
        var output = new TagHelperOutput("image", attributes, (_, _) =>
            Task.FromResult<TagHelperContent>(new DefaultTagHelperContent())) { TagMode = TagMode.SelfClosing };
        helper.Process(context, output);
        return output;
    }
}
