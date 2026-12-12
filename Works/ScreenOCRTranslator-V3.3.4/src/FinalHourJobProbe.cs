using System;
using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ScreenOCRTranslator;

// 2026-11-20 Steve Peng：追蹤實際 Python 工作的 Job 累計 CPU。venv 啟動程序本身可能沒有 CPU。
internal static class FinalHourJobProbe
{
    private static SafeFileHandle worker;

    internal static void Attach(SafeFileHandle job) => Volatile.Write(ref worker, job);

    internal static long CpuTime100ns()
    {
        var limit = Volatile.Read(ref worker);
        try
        {
            if (limit != null && QueryInformationJobObject(limit, 1, out var value,
                    (uint)Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero))
                return value.User + value.Kernel;
        }
        catch (ObjectDisposedException) { } // 剛退出時保留空值。
        return -1;
    }

    // 只核對實驗輸入逐位元組身分。排除各列補齊位元，不介入程式的影像比對。
    internal static void ReadFrame(Bitmap source, long session, long id)
    {
        if (NaturalActivity.Instrumented || !FinalHourProbe.Enabled || source.PixelFormat != PixelFormat.Format24bppRgb) return;
        long start = Stopwatch.GetTimestamp();
        int rowBytes = source.Width * 3;
        byte[] row = ArrayPool<byte>.Shared.Rent(rowBytes);
        BitmapData data = null;
        try
        {
            data = source.LockBits(new Rectangle(Point.Empty, source.Size), ImageLockMode.ReadOnly, source.PixelFormat);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int y = 0; y < source.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowBytes);
                hash.AppendData(row, 0, rowBytes);
            }
            FinalHourProbe.Identity(session, id, Convert.ToHexString(hash.GetHashAndReset()), start);
        }
        finally
        {
            if (data != null) source.UnlockBits(data);
            ArrayPool<byte>.Shared.Return(row);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        internal long User, Kernel, PeriodUser, PeriodKernel;
        internal uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
        out BasicAccounting value, uint length, IntPtr returnLength);
}
