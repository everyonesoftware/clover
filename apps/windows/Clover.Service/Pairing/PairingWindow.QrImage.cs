using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using ZXing;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        public async Task<string?> PickQrImageAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            nint hwnd = ownerHandle();
            if (hwnd == 0) return null;
            var picker = new FileOpenPicker();
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" }) picker.FileTypeFilter.Add(extension);
            InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync().AsTask(ct);
            if (file is null) return null;
            try
            {
                using var stream = await file.OpenAsync(FileAccessMode.Read).AsTask(ct);
                if (stream.Size > 24 * 1024 * 1024) throw Invalid();
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
                if (decoder.PixelWidth is 0 or > 8192 || decoder.PixelHeight is 0 or > 8192) throw Invalid();
                double scale = Math.Min(1, 2048d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                int width = Math.Max(1, (int)(decoder.PixelWidth * scale));
                int height = Math.Max(1, (int)(decoder.PixelHeight * scale));
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    new BitmapTransform { ScaledWidth = (uint)width, ScaledHeight = (uint)height },
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
                byte[] bgra = pixels.DetachPixelData();
                // Keep decoding off the UI thread. Do not write decoded text or pixels anywhere.
                return await Task.Run(() =>
                {
                    if (bgra.Length != width * height * 4) throw Invalid();
                    var source = new RGBLuminanceSource(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
                    var reader = new BarcodeReaderGeneric { AutoRotate = true };
                    reader.Options.PossibleFormats = [BarcodeFormat.QR_CODE];
                    reader.Options.TryHarder = true;
                    return reader.Decode(source)?.Text ?? throw Invalid();
                }, ct);
            }
            catch (Exception error) when (error is IOException or ArgumentException or System.Runtime.InteropServices.COMException)
            { throw Invalid(); }

            static InvalidDataException Invalid() => new("The selected image could not be read as a pairing QR code.");
        }
    }
}
