// Live check of the clock-cap path: CurveApply.Write with a flat clock more than 1000 MHz under the curve's top,
// read back, then stock + no cap again. Compile with src, /main:GpuLab.CapCheck. Admin. Args: mv mhz
using System;
using System.Linq;
using System.Threading;
namespace GpuLab
{
    internal static class CapCheck
    {
        private static int Main(string[] a)
        {
            int mv = int.Parse(a[0]), mhz = int.Parse(a[1]);
            string problem;
            bool ok = CurveApply.Write(new SavedCurve { Mv = mv, Mhz = mhz }, null, out problem);
            Console.WriteLine("write " + mv + " mV / " + mhz + " MHz: " + (ok ? "OK" : "FAILED: " + problem));
            var back = NvCurve.Read();
            if (back != null)
            {
                var top = back.OrderByDescending(p => p.VoltageMv).First();
                Console.WriteLine("top point " + top.VoltageMv + " mV: base " + top.BaseMhz + " offset " + top.OffsetMhz + " -> " + (top.BaseMhz + top.OffsetMhz));
                Console.WriteLine("edited points: " + back.Count(p => p.OffsetMhz != 0));
            }
            Thread.Sleep(1000);
            Console.WriteLine("reset: " + NvCurve.ResetToStock());
            back = NvCurve.Read();
            Console.WriteLine("edited after reset: " + (back == null ? -1 : back.Count(p => p.OffsetMhz != 0)));
            return ok ? 0 : 1;
        }
    }
}

