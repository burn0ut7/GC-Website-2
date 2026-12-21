// Fetch each verified archive revision once, and publish in sequence order even when
// parallel requests finish out of order. Missing revisions are absent from the manifest.
export async function* recordingBatches(info, base, get, signal) {
  let count = 0;
  let until = info.fromMs;
  const manifest = info.revisions;
  if (!Array.isArray(manifest) || !manifest.length || manifest.length !== info.validatedBatches ||
      manifest.some((r,i) => !Number.isSafeInteger(r) || r < 0 || (i && r <= manifest[i-1])))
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
  // Keep requests in flight during rendering. Publish only the ready prefix,
  // without waiting for a slower later revision or skipping an earlier one.
  const queue = [];
  let scheduled = 0;
  function fill() {
    while (queue.length < 4 && scheduled < manifest.length) {
      const entry = {};
      entry.done = read(manifest[scheduled++]).then(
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
    while (queue[0]?.rows) {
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
