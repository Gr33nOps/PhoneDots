# Open-source projects used by PhoneDots

The full licence texts are in the `licenses` folder.

| Project | Used for | Licence |
|---|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia), with [SkiaSharp](https://github.com/mono/SkiaSharp) and [HarfBuzz](https://github.com/harfbuzz/harfbuzz) | The window on Windows and Linux | MIT |
| [Lucide](https://github.com/lucide-icons/lucide) | Icons | ISC |
| [scrcpy](https://github.com/Genymobile/scrcpy) | Streams the phone's microphone | Apache-2.0 |
| [DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) 0.5.6 | Strong noise removal | MIT / Apache-2.0 |
| [RNNoise](https://github.com/xiph/rnnoise), via [RNNoise.Net](https://github.com/Yellow-Dog-Man/RNNoise.Net) | Light noise removal | BSD-3-Clause / MIT |
| [SoundTouch.Net](https://github.com/owoudenberg/soundtouch.net) | Giant and Helium voices | LGPL-2.1 |
| [NAudio](https://github.com/naudio/NAudio) | Recording and MP3 export | MIT |
| [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI), pretrained v2 48 kHz voice model | Real voices | MIT, with a note from its author that it is for research use and that users are responsible for the voices they make |
| [ContentVec](https://github.com/auspicious3000/contentvec) | Hears the words for real voices | MIT |
| [SwiftF0](https://github.com/lars76/swift-f0) | Hears the pitch for real voices | MIT |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) with DirectML (Windows) or its WebGPU plugin (Linux) | Runs the voice models on the graphics card | MIT (DirectML.dll has Microsoft's own licence) |
| [Concentus](https://github.com/lostromb/concentus) for C# and Java | Compresses the PC's sound for the phone (Opus) | BSD-3-Clause |
| [WebRTC audio processing](https://webrtc.googlesource.com/src/), via [SoundFlow](https://github.com/LSXPrime/SoundFlow) | Removes the PC's sound from the mic | BSD-3-Clause / MIT |
| [QRCoder](https://github.com/codebude/QRCoder) | Pairing QR code | MIT |
| [Zeroconf](https://github.com/novotnyllc/Zeroconf) | Finds the phone while pairing | MIT |
| [Figtree](https://github.com/erikdkennedy/figtree) | Typeface | OFL-1.1 |

On Windows, VB-Audio Virtual Cable is also required. It is free (donationware) but not open source.
On Linux, PhoneDots uses PulseAudio or PipeWire and LAME (LGPL-2.0) from the system.
