// Fetch each verified archive revision once, and publish in sequence order even when
// parallel requests finish out of order. Missing revisions are absent from the manifest.
export async function* recordingBatches(info, base, get, signal) {
  let count = 0;
  let until = info.fromMs;
  const manifest = info.revisions;
  if (!Array.isArray(manifest) || !manifest.length || manifest.length !== info.validatedBatches ||
      manifest.some((r,i) => !Number.isSafeInteger(r) || r < 0 || (i && r <= manifest[i-1])))
    throw new Error("Recording batch list is incomplete.");
  // Only ask for groups when this server advertises support. Older endpoints
  // ignore unknown query parameters and would silently skip later revisions.
  const span = Number.isInteger(info.batchSpan) ? Math.max(1, Math.min(info.batchSpan, 6)) : 1;
  async function read(revision, length) {
    const url = base + "/batches/" + revision + (length > 1 ? "?count=" + length : "");
    for (let attempt = 0; ; attempt++) {
      signal.throwIfAborted();
      try {
        return await get(url, signal, 64 * 1024 * 1024, 60000);
      } catch (error) {
        if (error.status === 413 && length > 1) {
          const half = Math.floor(length / 2);
          const left = await read(revision, half);
          return left.concat(await read(revision + half, length - half));
        }
        if (signal.aborted || attempt >= 2 || !(error.name === "TimeoutError" ||
          error instanceof TypeError || [429, 502, 503, 504].includes(error.status))) throw error;
        await new Promise(resolve => setTimeout(resolve, 500 * (attempt + 1)));
      }
    }
  }
  // Keep requests in flight during rendering. Publish only the ready prefix,
  // without waiting for a slower later revision or skipping an earlier one.
  const queue = [];
  let scheduled = 0;
  function fill() {
    while (queue.length < 4 && scheduled < manifest.length) {
      const entry = {};
      const revision = manifest[scheduled];
      let length = 1;
      // Start playback with the first available revision, then read consecutive
      // runs. Never request a hole in a partial recording.
      if (scheduled > 0)
        while (length < span && manifest[scheduled + length] === revision + length) length++;
      scheduled += length;
      entry.done = read(revision, length).then(
        rows => { entry.rows = rows; }, error => { entry.error = error; });
      queue.push(entry);
    }
  }
  fill();
  while (queue.length) {
    await queue[0].done;
    signal.throwIfAborted();
    if ("error" in queue[0]) throw queue[0].error;
    const rows = queue.shift().rows;
    while (span === 1 && queue[0]?.rows) {
      for (const row of queue.shift().rows) rows.push(row);
    }
    fill();
    count += rows.length;
    const complete = !queue.length;
    if (complete && count !== info.recordCount) throw new Error("Recording batch count changed. Refresh playback.");
    until = complete ? info.untilMs : rows.at(-1)?.timeMs ?? until;
    yield {rows, count, until, complete};
  }
}
