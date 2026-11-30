import { ArrayBufferTarget, Muxer } from "./vendor/mp4-muxer-5.2.2.mjs";

const byteLimit = 20_000_000;
const yieldTask = () => new Promise(resolve => setTimeout(resolve, 0));

export async function exportVideo({ durationMs, speed, prepare, render, signal, progress }) {
  if (!globalThis.VideoEncoder || !globalThis.VideoFrame)
    throw new Error("This browser cannot export MP4 video. Try a current desktop browser with H.264 encoding.");
  const seconds = Math.max(1 / 24, durationMs / speed / 1000);
  let bitrate = Math.min(4_000_000, Math.floor(byteLimit * 8 * .85 / seconds));
  for (let attempt = 0; attempt < 3; attempt++) {
    signal.throwIfAborted();
    const width = bitrate >= 350000 ? 1280 : bitrate >= 100000 ? 960 : 640;
    const height = width * 9 / 16;
    const fps = bitrate >= 500000 ? 24 : bitrate >= 150000 ? 15 : 6;
    const config = { codec: "avc1.42001f", width, height, bitrate, framerate: fps,
      latencyMode: "quality", avc: { format: "avc" } };
    if (!(await VideoEncoder.isConfigSupported(config)).supported)
      throw new Error("H.264 encoding is unavailable in this browser. Try a current desktop browser with H.264 support.");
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
      progress(attempt ? "Reducing file size…" : "Preparing map…");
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
          progress(`Encoding video · ${Math.floor(i / frames * 100)}%`);
          await yieldTask();
        }
      }
      await encoder.flush();
      signal.throwIfAborted();
      if (failure) throw failure;
      if (bytes <= byteLimit) {
        muxer.finalize();
        if (target.buffer.byteLength <= byteLimit)
          return new Blob([target.buffer], { type: "video/mp4" });
      }
    } finally {
      if (encoder.state !== "closed") encoder.close();
    }
    bitrate = Math.max(1000, Math.floor(bitrate * .55));
  }
  throw new Error("This recording exceeds 20 MB at this speed. Increase the export speed and try again.");
}
