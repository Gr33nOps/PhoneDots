using System;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>
/// DeepFilterNet noise removal, loaded through the LADSPA plugin its authors publish.
/// Much stronger than RNNoise on keyboards, voices and sudden sounds. Takes about a second to load.
/// </summary>
public sealed unsafe class DeepFilter : IDisposable
{
    private const string Library = "deep_filter_ladspa";
    private const int SampleRate = 48000;

    // Port numbers of the plugin's "deep_filter_mono" variant
    private const int AudioIn = 0, AudioOut = 1, FirstControl = 2;
    // Attenuation limit, min / max ERB / max DF thresholds, min buffer, post filter: the plugin's own defaults
    private static readonly float[] ControlValues = { 100f, -15f, 35f, 35f, 0f, 0f };

    [StructLayout(LayoutKind.Sequential)]
    private struct Descriptor
    {
        public uint UniqueId;
        public byte* Label;
        public int Properties;
        public byte* Name, Maker, Copyright;
        public uint PortCount;
        public int* PortDescriptors;
        public byte** PortNames;
        public void* PortRangeHints, ImplementationData;
        public delegate* unmanaged[Cdecl]<Descriptor*, ulong, IntPtr> Instantiate;
        public delegate* unmanaged[Cdecl]<IntPtr, ulong, float*, void> ConnectPort;
        public delegate* unmanaged[Cdecl]<IntPtr, void> Activate;
        public delegate* unmanaged[Cdecl]<IntPtr, ulong, void> Run;
        public void* RunAdding, SetRunAddingGain;
        public delegate* unmanaged[Cdecl]<IntPtr, void> Deactivate;
        public delegate* unmanaged[Cdecl]<IntPtr, void> Cleanup;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern Descriptor* ladspa_descriptor(ulong index);

    private readonly Descriptor* _plugin;
    private readonly float* _memory; // input frame, output frame, control values
    private IntPtr _handle;

    public DeepFilter()
    {
        _plugin = ladspa_descriptor(0);
        if (_plugin == null) throw new InvalidOperationException("DeepFilterNet has no mono plugin");
        _handle = _plugin->Instantiate(_plugin, SampleRate);
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("DeepFilterNet could not start");

        const int frame = VoiceProcessor.FrameSize;
        _memory = (float*)NativeMemory.AllocZeroed((nuint)(2 * frame + ControlValues.Length), sizeof(float));
        _plugin->ConnectPort(_handle, AudioIn, _memory);
        _plugin->ConnectPort(_handle, AudioOut, _memory + frame);
        for (int i = 0; i < ControlValues.Length; i++)
        {
            float* value = _memory + 2 * frame + i;
            *value = ControlValues[i];
            _plugin->ConnectPort(_handle, (ulong)(FirstControl + i), value);
        }
        if (_plugin->Activate != null) _plugin->Activate(_handle);
    }

    public void Process(float[] frame)
    {
        frame.AsSpan().CopyTo(new Span<float>(_memory, frame.Length));
        _plugin->Run(_handle, (ulong)frame.Length);
        new Span<float>(_memory + frame.Length, frame.Length).CopyTo(frame);
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        if (_plugin->Deactivate != null) _plugin->Deactivate(_handle);
        _plugin->Cleanup(_handle);
        _handle = IntPtr.Zero;
        NativeMemory.Free(_memory);
    }
}
