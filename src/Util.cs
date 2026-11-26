using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    internal static class Util
    {
        public static int FloorDiv(int a, int b) => (a >= 0 || a % b == 0) ? a / b : a / b - 1;

        public static void Notify(IServerPlayer? p, string msg)
        {
            p?.SendMessage(GlobalConstants.GeneralChatGroup, msg, EnumChatType.Notification);
        }

        public static void WritePngBgra(string path, int width, int height, byte[] pixelsBgra)
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bmp = new SKBitmap(info);
            Marshal.Copy(pixelsBgra, 0, bmp.GetPixels(), pixelsBgra.Length);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(path);
            data.SaveTo(fs);
        }
    }
}
