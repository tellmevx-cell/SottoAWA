using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;

namespace SottoAwA.Platform;

public static class ImageFiles
{
    public static FilePickerOptions Options(bool multiple)
    {
        var options = new FilePickerOptions { Title = multiple ? "选择一张或多张图片" : "选择本地 OCR 测试图片", AllowMultiple = multiple };
        var images = new FilePickerFileType("图片") { Patterns = { "*.png" } };
        if (ImagingCodecFeatures.IsJpegEnabled) { images.Patterns.Add("*.jpg"); images.Patterns.Add("*.jpeg"); }
        if (ImagingCodecFeatures.IsWebPEnabled) images.Patterns.Add("*.webp");
        if (ImagingCodecFeatures.IsBmpIcoEnabled) images.Patterns.Add("*.bmp");
        options.FileTypes.Add(images);
        return options;
    }

    public static async Task<Bitmap> ReadAsync(StorageFile file, CancellationToken ct)
    {
        const int maxBytes = 32 * 1024 * 1024;
        await using var input = await file.OpenReadAsync();
        if (input.CanSeek && input.Length > maxBytes) throw new InvalidOperationException("文件大于 32 MB");
        using var data = new MemoryStream();
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (data.Length + count > maxBytes) throw new InvalidOperationException("文件大于 32 MB");
            data.Write(buffer, 0, count);
        }
        ct.ThrowIfCancellationRequested();
        var bitmap = ImageDecoder.Decode(data.ToArray(), 24_000_000);
        if (bitmap.Format == PixelFormat.Bgra8888) return bitmap;
        using (bitmap) return Bitmap.FromRgbaUnpremultiplied(bitmap.ToRgbaUnpremultiplied(), bitmap.Size, PixelFormat.Bgra8888);
    }
}
