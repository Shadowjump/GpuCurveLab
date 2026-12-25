using System.Reflection;
using System.Runtime.InteropServices;

// Every [DllImport] (nvapi64, nvml, nvcuda, opengl32, ...) loads from System32 only, never from the exe's folder: the lab
// runs elevated, often from Downloads, where a planted nvml.dll would otherwise run as Administrator (audit F-01).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

[assembly: AssemblyTitle("GPU Curve Lab")]
[assembly: AssemblyProduct("GPU Curve Lab")]
[assembly: AssemblyDescription("Undervolt / overclock tool for NVIDIA GPUs (experimental)")]
[assembly: AssemblyVersion("0.3.15.1")]
[assembly: AssemblyFileVersion("0.3.15.1")]
