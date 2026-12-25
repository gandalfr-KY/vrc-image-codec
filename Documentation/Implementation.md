# Implementation notes

These notes describe the GPU implementation and its low-level components. Application code should use `ImageEncoder` and `ImageDecoder`, as documented in [README](../README.md). Low-level components remain public where Udon cross-behaviour calls and the benchmark require them; their fields are not the supported application API.

## Format-specific API

Both components advance automatically in their own `Update`. Call Begin once and observe completion; do not also call Step every Update. Step is exposed for a caller that deliberately owns scheduling instead of the component's Update.

| Operation | Encoder | Decoder |
| --- | --- | --- |
| Component | `AvifEncoder` | `AvifDecoder` |
| Input | `gpuTransform.inputTexture` | `inputAvif` (`byte[]`) |
| Start | `BeginEncoding()` | `BeginDecoding()` |
| Explicit step | `StepEncoding()` | `StepDecoding()` |
| Cancel | `CancelEncoding()` | `CancelDecoding()` |
| Result | `resultAvif` (`byte[]`) | `resultTexture` (`RenderTexture`) |
| State | `busy`, `complete`, `error`, `progress` | `busy`, `complete`, `error`, `progress` |

Render into `encoder.gpuTransform.inputTexture`, then call `encoder.BeginEncoding()`. When `complete` is true, pass `encoder.resultAvif` to `decoder.inputAvif` and call `decoder.BeginDecoding()`. When decoding completes, assign `decoder.resultTexture` to your display material. Low-level Editor integrations can create the matching decoder with `AvifEncoderSetup.CreateDecoder()`. Check `error` when an operation ends without completion.

Keep input bytes unchanged while decoding. The decoder owns its output RenderTexture and reuses it on the next decode; copy it with a GPU blit if a previous image must be retained. Cancel clears the public result/state but keeps GPU allocations for reuse. After cancelling an encode, wait until `gpuEntropy.readbackPending` is false before starting again; for decoding, wait for `decoder.readbackPending == false`. All state is local.

Editor code can call `VrcAvif.Encoder.Editor.AvifEncoderSetup.Configure(encoder, width, height, quality, load)`. Settings are validated there. Width and height must each be 16–1920 pixels, with at most 2,073,600 pixels. Default: 640×360, quality 60, 4:2:0. The optional final `subsampleChroma` argument selects 4:4:4 when false. Quality changes coding quality; load changes scheduling only. The GPU syntax count bounds the output buffer. Only the exact AVIF bytes are returned.

The matching decoder scheduling API is `AvifEncoderSetup.Configure(decoder, load)`. Both accept `AvifProcessingLoad.Gentle`, `Normal` and `Fast`. Newly configured encoders schedule 2/4/16 GPU diagonals per frame. Decoder reconstruction schedules 4/8/32 diagonals, with soft entropy submission budgets of 1/2/4 ms. Existing components keep their serialized scheduling values until reconfigured. `Fast` reduces frame scheduling waits at a higher per-frame cost; it does not change quality or the AVIF bitstream. Normal remains the default. There is no CPU encoding budget because encoding no longer traverses coefficients on Udon.

Adaptive CDF updates are always enabled. The experimental frozen-CDF encoder option and CPU entropy-coder path are removed.

The encoder GPU performs prediction, transform, quantization, coefficient traversal, syntax generation, all CDF updates, range coding and AVIF assembly. `AvifEncoder` coordinates the transform and `AvifGpuEntropy`; the latter owns intermediate textures and asynchronous readbacks. There is no coefficient readback or CPU-to-GPU symbol upload. There are two readbacks. A four-byte syntax count sizes the GPU records and bounds the padded output. The final readback contains a little-endian length prefix and the AVIF. Udon checks the length before copying exactly that many bytes to a new array. The Editor generates fixed probability tables and four container templates. The GPU selects a template and patches its length fields and quantizer for each photograph.

Prediction passes rasterize a narrow strip along `x + 2y` to preserve left, top and top-right dependencies. The encoder packs unfiltered quantized coefficients directly. CDEF runs only when displaying a decoded image. The legacy serialized `filteredTexture` reference is retained for existing components, with no runtime allocation.

The decoder validates the restricted headers on Udon, uploads the payload once and decodes 16 blocks per checkpoint. A single instanced geometry draw emits the updated range cursor, adaptive CDFs, neighbour metadata and decoded coefficients. Each instance still replays the required symbol prefix. A four-byte status readback rejects invalid entropy before reconstruction.

The decoder runs horizontal inverse transforms for the whole image once. Each step predicts luma on diagonal d and chroma on d-1, then commits the pixels with a second draw. This keeps CfL references complete and avoids reading from the current render target. The RGB pass applies the luma CDEF filter using the previously computed directions. A final four-byte readback fences the display texture before publication. The CPU submission budget does not bound GPU frame time.

Both codecs require PC shader model 5.0 and floating-point render targets. The AVIF decoder also requires geometry-shader instancing. Testing uses D3D11. Other graphics APIs and CPU architectures have not been validated.

For an existing encoder, run `AvifEncoderSetup.Configure(...)` once after upgrading. It adds/configures `gpuEntropy`, its three ordinary shaders and initial/header textures. Existing script GUIDs and the documented Begin/Step/Cancel/result API are retained. Intermediate transform fields use descriptive texture names with Unity serialization migration attributes. Reconfigure after upgrading. Diagnostic encoder fields `frameBudgetMs`, `entropySeconds`, `modeCounts` and the transform's old coefficient `result`/`readbackPending` are removed; consumers waiting for encoding readbacks should use `gpuEntropy.readbackPending`.

AVIF sampling is configured by the last `subsampleChroma` argument of `AvifEncoderSetup.Configure` (default true, 4:2:0). Reconfigure generated textures when changing sampling. Current 4:4:4 encoding uses DC chroma prediction. `CodecBuffers` shares texture lifecycle handling and `CodecCommon.hlsl` shares byte packing/color helpers; format-specific transforms and entropy coding remain separate.

### AVIF coverage

The encoder targets the single-image profiles in [AVIF 1.1](https://aomediacodec.github.io/av1-avif/v1.1.0.html). The decoder implements a subset of [AV1](https://aomediacodec.github.io/av1-spec/av1-spec.pdf). Successful fixture tests establish interoperability for those streams. They do not establish MIAF certification or bit-exact output for every legal stream.

| Area | Implemented | Boundaries |
| --- | --- | --- |
| Encoder | One primary `av01` item, `avif` major brand with `avif`, `mif1`, `miaf` and `MA1B` (Main 4:2:0) or `MA1A` (High 4:4:4). `pict` handler, `pitm`, `iinf/infe`, `iloc`, associated `ispe`, `pixi`, essential `av1C`, `nclx`. AV1 and container agree on dimensions, sampling, level and full-range CICP 1/13/6. | Lossy 8-bit SDR only. One AV1 tile, 64-pixel superblocks, 8×8 luma and 4×4 or 8×8 chroma transforms. Chroma sample position 0 (unspecified) for 4:2:0. |
| Dimensions | Width and height are signaled exactly. The encoder repeats edge samples to fill its last 8×8 block. Sequence and `av1C` use the first fitting level among 2.0, 2.1, 3.0, 3.1 and 4.0 based on picture area and both dimensions. | Each coded item and the grid canvas must fit 1920 pixels per side and 2,073,600 pixels total. The encoder additionally requires 16 pixels per side. |
| File layout | Bounded box traversal in either media/metadata order, 32/64-bit sizes, `free`, `uuid`, `pitm` 0/1, `iinf` 0/1, `infe` 2/3, `iloc` 0/1/2, file and `idat` construction with multiple extents, narrow and wide `ipma` indices. | 16 MiB file and assembled item limit, 1024 boxes, 128 items, 256 properties and 256 extents. External data references, item-relative construction and unknown essential properties are unsupported. |
| Composition | A primary `av01` or one level of equal-sized `av01` items in a `grid`, ordered by `iref/dimg`. Integral `clap`, counterclockwise `irot` and both `imir` axes on the primary, applied in association order. | At most 64 grid items. No nested grids, tile-local transforms or fractional crop edges. Auxiliary, thumbnail and metadata references are ignored. Output is opaque. |
| AV1 framing | Low-overhead LEB128 OBUs, reduced or regular sequence header, one visible key frame, combined frame or separate header and tile groups. Delimiters, padding and metadata are skipped. Uniform and nonuniform tile spacing. | At most 256 OBUs, 64 AV1 tiles and 4096 bytes of zero padding after tile stop bits per item. Requires an in-band sequence header. No animated AVIS, inter prediction, layered OBUs, decoder timing model, super-resolution or applied film grain. |
| Entropy and blocks | 64/128 superblocks, explicit stack for all ten partitions through 4×4, tile-local CDF reset, adaptive or frozen CDFs, segments, delta-Q, per-plane quantization matrices and single/multiple delta-LF. | No IntraBC. |
| Prediction and residual | DC, eight directional modes with angle deltas and edge filtering/upsampling, smooth/vertical/horizontal smooth, Paeth, filter intra, CfL and Y/UV palettes. Square and rectangular transforms through 64×64, largest, selected and lossless 4×4 sizes, DCT, ADST, identity, one-dimensional DCT and lossless WHT. | The intra transform sets for these key frames exclude inter-only combinations such as FLIPADST. |
| Filters | Vertical and horizontal deblocking, CDEF direction search and constrained filtering, Wiener and self-guided restoration including switchable units. | Shader rounding, padded edges, independent edge evaluation and restoration stripe handling can differ from reference implementations. Filtered output has an RGB tolerance, not a bit-exact guarantee. |
| Display | 8-bit 4:0:0, 4:2:0, 4:2:2 and 4:4:4. Primary `nclx` takes precedence over AV1 color information. Full and studio ranges, matrices 1 (BT.709), 5/6 (BT.601), 9 (BT.2020 non-constant luminance), full-range identity GBR and BT.601 fallback for unspecified coefficients. | RGB uses sRGB display conversion. Chroma position is parsed and checked against `av1C`. Nearest chroma uses the containing subsampling cell. For co-sited samples it chooses the earlier sample on a tie. No phase-aware interpolation, ICC processing, primary conversion, HDR tone mapping or 10/12-bit input. |

### Decoder scheduling and upgrade

Re-run `AvifEncoderSetup.Configure(decoder, load)` outside Play mode or create a new decoder. This installs the serialized probability and integer-transform tables. Existing components without the tables report a setup error for external bitstreams.

The package header selects the existing GPU entropy and diagonal reconstruction pipeline. That specialized grammar assumes the encoder's fixed partitions. The selector compares header fields, not encoder identity. If GPU entropy or stop-bit validation fails, a decoder with the external tables retries the item once with the general intra grammar.

For other headers, Udon retains the tile range decoder, partition stack, neighbor contexts and reconstruction samples across frames. Each step processes one partition, block header, palette diagonal or transform. The time budget is soft. A large transform can exceed it. The shader reads packed planes and per-4×4 edge data, applies filters, converts color and places each tile into the output. The external path can take many seconds, depending on content and scheduling. It is unsuitable for real-time image streams. No compute shader, native decoder or server is involved.

See the [ClientSim verification procedure](../Tests~/README.md#external-avif-and-encoder-validation) for fixture generation and the independent encoder checks.

There is no automatic codec fallback, network call, URL handling, encryption, synchronization or storage dependency. The package ID and script GUIDs are retained. Codec classes now use neutral names in `VrcImageCodec`; update source references when upgrading.

### Rate-distortion tuning and buffer layout

RDO weights are calculated from the pinned libaom 3.14.1 all-intra PSNR profile (8-bit, sharpness=0, no AQ/delta-Q), rather than a fixed coefficient times the AC quantizer squared. Let `q` be the luma DC dequantizer and `R = floor(q² × (3.3 + 0.0015 × q))`, from `rd.c`. Rate costs are in 1/512-bit units. With raw 4×4/8×8 coefficient SSE, mode selection uses `R × 4 / (128 × 512)`; the factor four compensates for the transform-domain SSE shift in `tx_search.c`. Coefficient optimization uses `round(R × 8 × P / 32) / (128 × 512)`, with `P=17` for Y and `P=13` for UV, matching all-intra `use_chroma_trellis_rd_mult=1` in `txb_rdopt.c`/`encodetxb.h`. Chroma shares the frame's luma-derived multiplier; its separate UV quantizer still controls dequantization.

`ModeRateWeight` and `CoefficientRateWeight` share this calculation across luma, chroma and CfL. Coefficient decisions use the trellis weight; final candidate scores use the mode weight. The luma prediction shortlist estimates coefficient bits with the same CDF-derived cost functions as the final candidates, without the former per-zero/EOB heuristic penalties. This ports the weighting/unit conventions, not the complete libaom mode search: candidate limits, frozen cost estimates, approximate UV/transform syntax costs and this library's restricted transform profile remain. Compression and quality can change; decisions are not claimed identical to libaom.

The encoder stores each 22-bit syntax event and its original index in an RGFloat sort record. Only two channels are needed for interval bounds. Each range token fits exactly into one RFloat as two 10-bit bounds and a 4-bit count of trailing symbols. CDF checkpoints cover 256 events. The range coder fetches eight independent tokens at a time while preserving serial arithmetic and checkpoints every 2048 symbols. Unpropagated range digits occupy at most nine bits and are exact in ARGBHalf.

For N symbols the tile needs at most **ceil((13N + 1) / 8)** bytes. The minimum range interval is four, so normalization to at least 32768 costs at most 13 shifts per symbol. The initial bit count is -9 and termination adds 10. Each flush subtracts the exact number of bits emitted. The longest header, a four-byte prefix and padding to 1024 RGBA pixels per row complete the allocation. Spare rows can be reused for smaller workloads within a factor of two. This trades extra readback bandwidth for eliminating the separate length wait.

Each decoder state atlas starts with four RGBAFloat cells per CDF context (4096 contexts), two cursor cells and two neighbour cells per block in a nine-row ring. One superblock row spans eight block rows, with one extra row for top references. Only these state rows are copied at each checkpoint. Aligned 4x4 block chunks alternate between atlases on bit 2 of block X in Morton order. Packets below the state rows therefore survive the swaps. Each decoded packet has two mode cells and 24 or 48 four-coefficient cells. The encoder's separate syntax packet still has 99 or 195 RGBA byte words.

Editor container/frame headers grow while being written; they have no 600/64-byte scratch reservations. Their four payload-length variants are packed into a texture sized from their actual lengths. Decoder container walking is bounded by input length and positive box sizes, without an arbitrary box-count or 300-byte minimum gate. Bounds, format, GPU failure and cancellation/readback ownership checks remain.

## GPU JPEG API

Low-level Editor integrations can create the JPEG pair with `JpegCodecSetup.Create()` or a decoder with `JpegCodecSetup.CreateDecoder()`. Applications should use the common ImageEncoder/ImageDecoder API described in README.

| Operation | Encoder | Decoder |
| --- | --- | --- |
| Component | `JpegEncoder` | `JpegDecoder` |
| Input | `inputTexture` (`Texture`, matching width/height) | `inputJpeg` (`byte[]`) |
| Start | `BeginEncoding()` | `BeginDecoding()` |
| Cancel | `CancelEncoding()` | `CancelDecoding()` |
| Output | `resultJpeg` (`byte[]`) | `resultTexture` (`RenderTexture`) |
| State | `busy`, `complete`, `error`, `progress`, `readbackPending`, `elapsedSeconds` | Same |

Call Begin once; GPU commands and readback callbacks finish the job without a Step/Update loop. Poll `complete`/`error`. While a job is busy, leave its settings, input, and material unchanged. Serialized materials are templates; each codec creates its own mutable runtime instance on first use. Working render targets are also per instance. Immutable probability, Huffman and header tables remain shared. After Cancel, wait for `readbackPending == false` before restarting. The decoder owns/reuses its result texture; GPU-blit a copy to keep an earlier image.

Encoder settings: width/height 1–1920, at most 2,073,600 pixels, quality 1–100 (default 60), 8-bit SDR YCbCr **4:4:4** by default; set `subsampleChroma = true` for **4:2:0**. Odd dimensions are padded internally and cropped correctly on output. `linearInput` should match the input texture's sampled color space (normally true in a Linear project; false for an uploaded texture containing raw sRGB bytes). `linearOutput` normally matches the project's color space. Decoder output is RGBAHalf for linear output (to preserve dark detail) and RGBA32 for sRGB output. There is no fixed byte-size cap.

The output is a normal JFIF Baseline JPEG with Annex K Huffman tables, interleaved three-component scan and a restart interval of **one MCU (8×8 for 4:4:4, 16×16 for 4:2:0)**. This deliberately trades some compression for independent GPU entropy work. Standard JPEG readers can display it. The matching GPU decoder accepts exactly this header/profile (arbitrary dimensions, quantization tables and entropy payload within that profile), **not arbitrary JPEG**: progressive JPEG, 4:2:2, other marker layouts/tables and JPEGs without restart markers are rejected.

GPU encoder: color conversion/subsampling → separable DCT/quantization → segment byte counts → prefix sum → direct entropy coding into the assembled JPEG → one readback containing the length and JPEG. Working capacity is derived from the MCU count and the baseline JPEG bit bound: at most 16 Huffman bits plus 11 DC amplitude bits, and 16 plus 10 bits for each of 63 AC coefficients per block; segment padding, byte stuffing, restart markers and the container header are included. This avoids a separate length-only completion wait at the cost of transferring unused capacity. The buffer is reused, and only the actual JPEG bytes are copied into the public result array. There is no fixed output-byte cap, overflow retry or alternate API. Texture allocation and byte packing helpers remain shared with AVIF.


GPU decoder: byte upload → header validation → parallel restart-marker indexing → prefix sum → block-start states/Huffman decoding → dequantization/separable IDCT → RGB conversion and validation. CPU reads only width, height and sampling hints to allocate bounded textures; the complete header is still validated on GPU before a result is published. One final status readback completes decoding. Reconstructed pixels remain on GPU. CPU responsibilities are input/result buffer copies, allocations, command submission and completion state. No CPU JPEG image coding or native runtime plugin is used. This follows the restart-segment parallelism described by [GPUJPEG](https://github.com/CESNET/GPUJPEG); CUDA source was not transplanted into Udon.

JPEG needs PC shader model 5.0 and floating-point render targets. Encoding and decoding retain their working textures for reuse (large floating-point coefficient/IDCT buffers plus an encoded-output buffer sized from the actual result; memory depends on resolution and subsampling). First-use allocation/driver compilation can stall frames. A fast completion time does not guarantee a small maximum frame time. Call Cancel to cancel a result; it cannot interrupt GPU work already submitted.


## Resource ownership

Serialized material/render-target assets describe the layout. Runtime codecs allocate their own mutable materials and AVIF transform surfaces on first use; ImageEncoder owns a separate snapshot before invoking either codec. The input RenderTexture remains consumer-owned. Runtime allocations are reused and released by their owner. Editor reconfiguration detaches shared mutable assets, including AVIF header templates, before modifying them, so editing a duplicated encoder does not resize another encoder’s resources. Immutable lookup tables can stay shared.

Udon does not expose Material constructors. The Editor creates disabled, meshless Renderer children with the material templates. Their material/materials getters create per-instance runtime materials; they submit no visible draws. Callers do not configure these children.
