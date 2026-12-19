// Compile-time surface only. Resolve enum members by name against the actual runtime.
using System.Runtime.InteropServices;

namespace SDRSharp.Radio;
public enum DetectorType { }
public enum ProcessorType { }
[StructLayout(LayoutKind.Sequential)]
public struct Complex { public float Real; public float Imag; }
public interface IBaseProcessor { bool Enabled { get; set; } }
public interface IStreamProcessor : IBaseProcessor { double SampleRate { set; } }
public unsafe interface IRealProcessor : IStreamProcessor { void Process(float* buffer, int length); }
public unsafe interface IIQProcessor : IStreamProcessor { void Process(Complex* buffer, int length); }
