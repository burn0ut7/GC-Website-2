// Publish only complete time windows so seeking never crosses unloaded data.
export async function* recordingWindows(info, base, get, signal) {
  let count = 0;
  let lastSequence = 0;
  let start = info.fromMs;
  do {
    const rows = [];
    const end = Math.min(start + (count ? 30000 : 10000), info.untilMs);
    let cursor = lastSequence;
    do {
      const page = await get(
        `${base}/records?fromMs=${start}&untilMs=${end}&afterSequence=${cursor}&limit=500`,
        signal,
      );
      if (signal.aborted) return;
      for (const row of page.records) {
        if (row.sequence <= lastSequence) continue;
        rows.push(row);
        lastSequence = row.sequence;
        count++;
      }
      if (page.nextAfterSequence != null && page.nextAfterSequence <= cursor)
        throw new Error(
          "The record cursor did not advance. Press Reload to retry.",
        );
      cursor = page.nextAfterSequence;
    } while (cursor != null);
    yield {
      rows, count,
      until: end,
      complete: end === info.untilMs,
    };
    if (end === info.untilMs) break;
    start = end;
  } while (true);
  if (count !== info.recordCount)
    throw new Error("Recording has missing records. Press Reload to retry.");
}
