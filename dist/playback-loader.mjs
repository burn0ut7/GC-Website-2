// Fetch each verified archive revision once, and publish in sequence order even when
// parallel requests finish out of order. Missing revisions are absent from the manifest.
export async function* recordingBatches(info, base, get, signal) {
  let count = 0;
  let until = info.fromMs;
  const manifest = info.revisions;
  if (!Array.isArray(manifest) || manifest.length !== info.validatedBatches)
    throw new Error("Recording batch list is incomplete.");
  async function read(revision) {
    for (let attempt = 0; ; attempt++) {
      try {
        return await get(base + "/batches/" + revision, signal, 64 * 1024 * 1024, 60000);
      } catch (error) {
        if (signal.aborted || attempt >= 2 || !(error.name === "TimeoutError" ||
          error instanceof TypeError || [429, 502, 503, 504].includes(error.status))) throw error;
        await new Promise(resolve => setTimeout(resolve, 500 * (attempt + 1)));
        signal.throwIfAborted();
      }
    }
  }
  for (let i = 0; i < manifest.length;) {
    const group = manifest.slice(i, i + (i ? 3 : 1));
    const batches = await Promise.all(group.map(read));
    signal.throwIfAborted();
    const rows = batches.flat();
    i += group.length;
    count += rows.length;
    const complete = i === manifest.length;
    if (complete && count !== info.recordCount) throw new Error("Recording batch count changed. Refresh playback.");
    until = complete ? info.untilMs : rows.at(-1)?.timeMs ?? until;
    yield {rows, count, until, complete};
  }
}
