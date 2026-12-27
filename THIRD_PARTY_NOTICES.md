# Third-party notices

MapPorter contains no maps, models, textures, sounds or other game content.

## s&box (Facepunch Studios Ltd), MIT licence
`SboxUnwrap` in `src/Lightmaps.cs` follows the engine's `LightmapUnwrap.cs`, so that MapPorter's lightmaps line up with
the ones s&box expects. Source: https://github.com/Facepunch/sbox-public

    Copyright (c) 2025 Facepunch Studios Ltd

    Permission is hereby granted, free of charge, to any person obtaining a copy
    of this software and associated documentation files (the "Software"), to deal
    in the Software without restriction, including without limitation the rights
    to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
    copies of the Software, and to permit persons to whom the Software is
    furnished to do so, subject to the following conditions:

    The above copyright notice and this permission notice shall be included in all
    copies or substantial portions of the Software.

    THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
    IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
    FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
    AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
    LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
    OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
    SOFTWARE.


## Source SDK 2013 (Valve Corporation), Source 1 SDK licence
Valve's published source was read to learn how the Source engine reads and lights its files. MapPorter's code is its own
C#, but some formulas follow that source. The SDK is Copyright (c) Valve Corporation, all rights reserved, under the
Source 1 SDK licence: https://github.com/ValveSoftware/source-sdk-2013/blob/master/LICENSE

Whatever in MapPorter counts as part of the SDK, or a modification of it, stays under that licence and not under
MapPorter's MIT licence. It may only be distributed free of charge. This mostly concerns the lighting code in
`src/ModelLighting.cs`, `src/Ambient.cs`, `src/Lightmaps.cs`, `src/GmodDraw.cs` and `src/sbox/mapporter_gmod.shader`, the
material rules in `src/Materials.cs`, and the effects in `src/sbox/MpPrtEffects.csx`.

## Packages
- LZMA-SDK (NuGet), a package of Igor Pavlov's LZMA SDK
- System.IO.Hashing and the .NET runtime (Microsoft and .NET Foundation), MIT licence
