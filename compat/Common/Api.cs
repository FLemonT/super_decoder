// Minimal compile-time contracts for .NET 8. Never install these assemblies.
using SDRSharp.Radio;
namespace SDRSharp.Common;
public interface ICanLazyLoadGui { void LoadGui(); }
public interface ISharpPlugin
{
    void Initialize(ISharpControl control);
    void Close();
    UserControl Gui { get; }
    string DisplayName { get; }
}
public interface ISharpControl
{
    long Frequency { get; }
    long CenterFrequency { get; }
    DetectorType DetectorType { get; }
    void RegisterStreamHook(object streamHook, ProcessorType processorType);
    void UnregisterStreamHook(object streamHook);
}
