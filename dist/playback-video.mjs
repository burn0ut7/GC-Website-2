import { ArrayBufferTarget, Muxer } from "./vendor/mp4-muxer-5.2.2.mjs";

const yieldTask = () => new Promise(resolve => setTimeout(resolve, 0));

export async function exportVideo({ durationMs, speed, prepare, render, signal, progress, byteLimit = 20_000_000 }) {
  if (!globalThis.VideoEncoder || !globalThis.VideoFrame)
    throw new Error("This browser cannot export MP4 video. Try a current desktop browser with H.264 encoding.");
  const seconds = Math.max(1 / 24, durationMs / speed / 1000);
  const budget = Math.max(1000, Math.floor(byteLimit * 8 * .95 / seconds));
  // Prefer more spatial detail for map symbols before increasing frame rate.
  const profiles = [
    [640, 6, 0], [960, 12, 100_000], [960, 15, 150_000],
    [1280, 20, 350_000], [1280, 30, 650_000],
    [1920, 30, 1_200_000], [1920, 60, 3_000_000],
  ];
  let level = profiles.findLastIndex(([, , threshold]) => budget >= threshold);
  let bitrate = Math.min(8_000_000, budget);
  let best;
  let reductions = 0;
  while (level >= 0) {
    signal.throwIfAborted();
    const [width, fps] = profiles[level];
    const height = width * 9 / 16;
    const config = { codec: fps > 30 ? "avc1.42002a" : width > 1280 ? "avc1.420028" : "avc1.42001f", width, height, bitrate, framerate: fps,
      latencyMode: "quality", avc: { format: "avc" } };
    if (!(await VideoEncoder.isConfigSupported(config)).supported) {
      if (best) {
        if (++level === profiles.length) return best;
      } else if (--level < 0) {
        throw new Error("H.264 encoding is unavailable in this browser.");
      }
      continue;
    }
    const frames = Math.max(1, Math.ceil(seconds * fps));
    const target = new ArrayBufferTarget();
    const muxer = new Muxer({ target, video: { codec: "avc", width, height }, fastStart: "in-memory" });
    let failure, bytes = 0;
    const encoder = new VideoEncoder({
      output(chunk, meta) {
        bytes += chunk.byteLength;
        if (!failure && bytes <= byteLimit) {
          try { muxer.addVideoChunk(chunk, meta); } catch (error) { failure = error; }
        }
      },
      error(error) { failure = error; },
    });
    try {
      encoder.configure(config);
      progress(`Preparing ${width}x${height} at ${fps} fps...`);
      const surface = await prepare(width, height);
      for (let i = 0; i < frames; i++) {
        signal.throwIfAborted();
        if (failure) throw failure;
        if (bytes > byteLimit) break;
        render(frames === 1 ? 0 : durationMs * i / (frames - 1));
        const stamp = index => Math.round(index * seconds * 1e6 / frames);
        const frame = new VideoFrame(surface, { timestamp: stamp(i), duration: stamp(i + 1) - stamp(i) });
        try { encoder.encode(frame, { keyFrame: i % (fps * 4) === 0 }); }
        finally { frame.close(); }
        if (encoder.encodeQueueSize >= 8) await encoder.flush();
        if (i % 6 === 0) {
          progress(`Encoding ${width}x${height} at ${fps} fps · ${Math.floor(i / frames * 100)}%`);
          await yieldTask();
        }
      }
      await encoder.flush();
      signal.throwIfAborted();
      if (failure) throw failure;
      if (bytes <= byteLimit) {
        muxer.finalize();
        if (target.buffer.byteLength <= byteLimit) {
          best = new Blob([target.buffer], { type: "video/mp4" });
          if (++level === profiles.length || best.size >= byteLimit * .97) return best;
          bitrate = Math.min(8_000_000, Math.ceil(bitrate * Math.min(2, byteLimit * .97 / best.size)));
          continue;
        }
      }
    } catch (error) {
      signal.throwIfAborted();
      if (best && (failure || error.name === "EncodingError" || error.name === "NotSupportedError")) return best;
      throw error;
    } finally {
      if (encoder.state !== "closed") encoder.close();
    }
    if (best) return best;
    if (++reductions > 3) break;
    level = Math.max(0, level - 1);
    bitrate = Math.max(1000, Math.floor(bitrate * .75));
  }
  throw new Error("This recording exceeds the video size limit at this speed.");
}
