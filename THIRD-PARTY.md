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
| [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI) (Retrieval-based Voice Conversion), its base model retrained for live use | Real voices | MIT |
| [ContentVec](https://github.com/auspicious3000/contentvec), retrained for live use | Hears the words for the real voices | MIT |
| [AstraF0](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI/tree/main/infer/astraf0) | Hears the pitch for the real voices | MIT |
| [VCTK Corpus](https://datashare.ed.ac.uk/handle/10283/3443), mixed from the voices of several speakers | Who the real voices are | CC BY 4.0 |
| [FLEURS](https://huggingface.co/datasets/google/fleurs) | Speech in eleven languages for the retraining | CC BY 4.0 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | Runs the voice models | MIT |
| [Concentus](https://github.com/lostromb/concentus) for C# and Java | Compresses the PC's sound for the phone (Opus) | BSD-3-Clause |
| [WebRTC audio processing](https://webrtc.googlesource.com/src/), via [SoundFlow](https://github.com/LSXPrime/SoundFlow) | Removes the PC's sound from the mic | BSD-3-Clause / MIT |
| [QRCoder](https://github.com/codebude/QRCoder) | Pairing QR code | MIT |
| [Zeroconf](https://github.com/novotnyllc/Zeroconf) | Finds the phone while pairing | MIT |
| [Figtree](https://github.com/erikdkennedy/figtree) | Typeface | OFL-1.1 |

On Windows, VB-Audio Virtual Cable is also required. It is free (donationware) but not open source.
On Linux, PhoneDots uses PulseAudio or PipeWire and LAME (LGPL-2.0) from the system.
