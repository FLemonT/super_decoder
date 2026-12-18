// Compile-time surface only. Resolve enum members by name against the actual runtime.
namespace SDRSharp.Radio;
public enum DetectorType { }
public enum ProcessorType { }
public interface IBaseProcessor { bool Enabled { get; set; } }
public interface IStreamProcessor : IBaseProcessor { double SampleRate { set; } }
public unsafe interface IRealProcessor : IStreamProcessor { void Process(float* buffer, int length); }
