using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;

namespace Exam.Student.Views;

/// <summary>
/// WinRT RenderToStreamAsync 的进程共享设备可能在 Windows.Data.Pdf.dll 卸载时才释放，
/// 导致 DXGI 在 DllMain 内释放最后一个工厂引用并抛出异常。改由调用方拥有渲染器、
/// 图形设备和纹理，返回普通 WPF 位图前在渲染线程按相反顺序释放它们。
/// </summary>
internal static class PdfPageRenderer
{
    private static readonly object RenderLock = new();
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiSurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");

    public static BitmapSource Render(PdfPage page, int width, int height, CancellationToken cancellationToken)
    {
        // PdfCreateRenderer 一次渲染一页，快速换题时避免并发创建。
        lock (RenderLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return RenderCore(page, width, height);
        }
    }

    private static BitmapSource RenderCore(PdfPage page, int width, int height)
    {
        // WARP 是系统自带的软件光栅器，不依赖学生机的独立显卡或厂商驱动。
        const int warp = 5, bgraSupport = 0x20, sdkVersion = 7;
        const int bindRenderTarget = 0x20, bindShaderResource = 0x08, staging = 3, cpuRead = 0x20000, mapRead = 1;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, warp, 0, bgraSupport, 0, 0, sdkVersion,
            out var devicePtr, out _, out var contextPtr));
        using var device = new ComHandle(devicePtr);
        using var context = new ComHandle(contextPtr);
        using var dxgi = device.Query(DxgiDevice);
        Marshal.ThrowExceptionForHR(PdfCreateRenderer(dxgi.Pointer, out var rendererPtr));
        using var renderer = new ComHandle(rendererPtr);
        var description = new TextureDescription(width, height) { BindFlags = bindRenderTarget | bindShaderResource };
        using var target = device.Texture(description);
        using var surface = target.Query(DxgiSurface);
        var parameters = new RenderParameters(width, height);
        var pagePtr = ((WinRT.IWinRTObject)page).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(renderer.Method<RenderPageToSurface>(3)(rendererPtr, pagePtr, surface.Pointer, default, in parameters));
        GC.KeepAlive(page);

        using var readback = device.Texture(new TextureDescription(width, height) { Usage = staging, CpuAccess = cpuRead });
        context.Method<CopyResource>(47)(contextPtr, readback.Pointer, target.Pointer);
        Marshal.ThrowExceptionForHR(context.Method<Map>(14)(contextPtr, readback.Pointer, 0, mapRead, 0, out var mapped));
        try
        {
            // BitmapSource.Create 将像素复制到 WPF 管理的位图；解映射后不再引用原生缓冲区。
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, mapped.Data,
                checked(mapped.RowPitch * height), mapped.RowPitch);
            image.Freeze();
            return image;
        }
        finally { context.Method<Unmap>(15)(contextPtr, readback.Pointer, 0); }
    }

    // COM 方法顺序来自 Windows SDK d3d11.h 和 windows.data.pdf.interop.h。
    private sealed class ComHandle(nint pointer) : IDisposable
    {
        internal nint Pointer => pointer;
        internal T Method<T>(int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), slot * IntPtr.Size));

        internal ComHandle Query(Guid id)
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(pointer, in id, out var result));
            return new ComHandle(result);
        }

        internal ComHandle Texture(TextureDescription description)
        {
            Marshal.ThrowExceptionForHR(Method<CreateTexture2D>(5)(pointer, in description, 0, out var texture));
            return new ComHandle(texture);
        }

        public void Dispose() => Marshal.Release(pointer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription(int width, int height)
    {
        public int Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = 87; // B8G8R8A8_UNORM
        public int Samples = 1, Quality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderParameters(int width, int height)
    {
        public float Left, Top, Right, Bottom;
        public int Width = width, Height = height;
        public float Red = 1, Green = 1, Blue = 1, Alpha = 1;
        public byte IgnoreHighContrast = 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedTexture { public nint Data; public int RowPitch, DepthPitch; }

    private delegate int CreateTexture2D(nint device, in TextureDescription description, nint data, out nint texture);
    private delegate int RenderPageToSurface(nint renderer, nint page, nint surface, System.Drawing.Point offset, in RenderParameters parameters);
    private delegate void CopyResource(nint context, nint destination, nint source);
    private delegate int Map(nint context, nint resource, int index, int type, int flags, out MappedTexture data);
    private delegate void Unmap(nint context, nint resource, int index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driver, nint software, int flags, nint levels,
        int count, int sdk, out nint device, out int level, out nint context);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("Windows.Data.Pdf.dll")]
    private static extern int PdfCreateRenderer(nint device, out nint renderer);
}
