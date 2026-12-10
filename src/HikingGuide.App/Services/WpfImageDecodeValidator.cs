using System.IO;
using System.Windows.Media.Imaging;
using HikingGuide.Application.Media;

namespace HikingGuide.App.Services;

public sealed class WpfImageDecodeValidator : IImageDecodeValidator
{
    public bool CanDecode(byte[] bytes)
    {
        try
        {
            var frame = ProjectPhotoDecoder.Decode(bytes);
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || frame.Format.BitsPerPixel <= 0) return false;
            // Decode the entire frame in bounded chunks, including images accepted by their header.
            var stride = checked((frame.PixelWidth * frame.Format.BitsPerPixel + 7) / 8);
            var rows = Math.Min(frame.PixelHeight, 32);
            var pixels = new byte[checked(stride * rows)];
            for (var y = 0; y < frame.PixelHeight; y += rows)
                frame.CopyPixels(new System.Windows.Int32Rect(0, y, frame.PixelWidth,
                    Math.Min(rows, frame.PixelHeight - y)), pixels, stride, 0);
            return true;
        }
        catch { return false; }
    }
}
