# AVIF interoperability measurements

Unity 2022.3.22f1, Worlds SDK 3.10.5, ClientSim, D3D11, Linear, RTX 3050 and Ryzen 5 5600. The benchmark called compiled Udon behaviours. Results include frame pacing and first-use costs. Timings vary with system load. See [reproduction steps](README.md#external-avif-and-encoder-validation) and the [scope of support](../Documentation/Implementation.md#avif-coverage).

## External inputs

All 36 valid cases passed the maximum 3 and RMS 1.5 RGB thresholds. All nine invalid or unsupported cases returned an error. The tests ran in three batches (11, 5 and 29 cases) because of low system memory. Each row uses one completed decode. For the last batch the Editor compiled decoder shader passes before Play mode after a cold compile exceeded the 10-second Udon watchdog. Errors are absolute channel differences on the 0–255 scale, including Unity readback. FFmpeg 8.0.1 decoded native YUV or GBR. NumPy applied range, matrix, nearest chroma and display operations. The grid reference assembles its individual source images independently.

FFmpeg used libaom for the `aom-` inputs. SVT-AV1 4.3.0 was available through PyAV 19.1.0. Pillow 13.0.0 used libavif 1.4.2 with libaom. No rav1e encoder was available. No browser was tested.

| Input | Feature | Output | Sampling | Seconds | Max | RMS |
| --- | --- | --- | --- | ---: | ---: | ---: |
| aom-default | FFmpeg default key frame, BT.709 limited | 256×144 | 420 | 4.275 | 1 | 0.2425 |
| aom-qmatrix | Inverse quantization matrices, level 5 | 128×96 | 420 | 1.664 | 1 | 0.2201 |
| aom-segments | Variance AQ, segments | 128×96 | 420 | 1.508 | 1 | 0.2215 |
| aom-still | Reduced still header | 128×96 | 420 | 1.436 | 1 | 0.1989 |
| aom-444 | BT.601 full | 128×96 | 444 | 1.985 | 1 | 0.2053 |
| aom-422 | Professional profile | 96×64 | 422 | 1.055 | 1 | 0.1919 |
| aom-gray | Monochrome | 96×64 | 400 | 0.867 | 0 | 0.0000 |
| aom-odd | Odd edges | 321×181 | 420 | 6.362 | 1 | 0.1877 |
| aom-500 | Non-aligned edges | 500×333 | 420 | 13.472 | 3 | 0.1923 |
| aom-portrait | Portrait | 97×173 | 420 | 1.968 | 2 | 0.1901 |
| aom-tiles | 2×2 AV1 tiles | 256×256 | 420 | 6.934 | 1 | 0.2073 |
| aom-groups | Four tile groups, frozen CDFs | 256×256 | 420 | 6.150 | 1 | 0.2014 |
| aom-128sb | Flat color, 128×128 superblocks | 1920×1080 | 420 | 9.243 | 0 | 0.0000 |
| aom-lossless | Lossless WHT | 64×64 | 420 | 1.455 | 1 | 0.1788 |
| aom-flat | Flat color | 64×64 | 420 | 0.032 | 0 | 0.0000 |
| aom-flat-gray | Flat monochrome | 64×64 | 400 | 0.010 | 0 | 0.0000 |
| aom-palette420 | Y and UV palettes | 128×96 | 420 | 1.615 | 1 | 0.2006 |
| aom-palette444 | Y and UV palettes | 128×96 | 444 | 2.231 | 0 | 0.0000 |
| aom-identity | Lossless identity GBR | 97×81 | 444 | 6.679 | 0 | 0.0000 |
| pillow-libavif | Pillow via libavif | 160×90 | 420 | 2.443 | 1 | 0.1905 |
| svt-deltaq | SVT-AV1 via PyAV, delta-Q | 128×96 | 420 | 1.595 | 1 | 0.1970 |
| aom-grid | Four distinct items, cropped grid | 504×282 | 420 | 4.826 | 1 | 0.1235 |

## Container and display cases

These tests reuse a 321×181 package stream. They exercise 64-bit sizes and offsets, a large UUID box, metadata after media, 32-bit item IDs, wide property indices, discontiguous extents and individual variations below. The rotation suffix is the number of counterclockwise quarter-turns. The combined case crops, rotates 90° and mirrors.

| Variant | Seconds | Max | RMS |
| --- | ---: | ---: | ---: |
| padded | 0.172 | 1 | 0.1521 |
| after | 0.192 | 1 | 0.1521 |
| idat | 0.186 | 1 | 0.1521 |
| split | 0.169 | 1 | 0.1521 |
| grid | 0.772 | 1 | 0.1523 |
| crop | 0.190 | 1 | 0.1648 |
| mirror0 | 0.168 | 1 | 0.1521 |
| mirror1 | 0.174 | 1 | 0.1521 |
| rotate1 | 0.173 | 1 | 0.1521 |
| rotate2 | 0.196 | 1 | 0.1521 |
| rotate3 | 0.166 | 1 | 0.1521 |
| combined | 0.170 | 1 | 0.1648 |
| 709 | 0.171 | 1 | 0.2236 |
| 2020 | 0.169 | 1 | 0.1789 |

The decoder rejected an actual 10-bit image, an AVIS brand, invalid pixel information, oversized dimensions, invalid large box or extent sizes, a truncated container and two truncated entropy streams.

## Package output

The round-trip benchmark passed all 180 cases against FFmpeg. The AVIF maximum was 1 and the largest RMS was 0.2357. The JPEG maximum was 3 and the largest RMS was 0.7138. All 90 AVIF frame OBUs matched the pre-change streams byte for byte. The container and sequence headers changed. Six additional round trips covered 321×181, 500×333 and 65×1591 in both sampling modes. They passed with maximum 1 and worst RMS 0.1783. All 96 files passed the encoder checker, FFmpeg, PyAV with dav1d and Pillow with libavif.

The round-trip run preceded the final tile stop-bit checks and general decoder refinements. A separate ClientSim replay of all 96 AVIF streams on the final decoder passed with maximum 1 and worst RMS 0.2357. The 90 standard inputs took 68.851 s to decode in that replay. Shader compilation was outside the timer. To limit disk usage, the verifier compared each readback with FFmpeg and discarded the raw RGBA after each successful comparison.

The 90 AVIF cases in the round-trip run totaled 81.653 s for encoding and 75.399 s for decoding. Earlier measurements for `7660ea8` were 51.186 s and 48.778 s. The machine had substantial concurrent GPU load during the new run. A fresh `7660ea8` control ran out of memory creating a D3D11 render target after 126 successful cases. The 63 common successful AVIF cases totaled 37.621 s encode and 30.968 s decode on that control, versus 35.447 s and 28.762 s on this branch. This partial comparison cannot establish a regression-free full run or the previously reported speedups.
