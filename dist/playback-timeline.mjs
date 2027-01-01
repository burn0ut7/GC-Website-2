import {combatCheckpoints} from "./playback-checkpoints.mjs";
import {latest} from "./playback-model.mjs";
import {withLocation} from "./hit-locations.mjs";

const activityTypes = new Set(["shot", "grenade", "damage", "death", "detonation"]);

// Count each combat event once, as batches arrive. A single SVG path keeps the
// strip inexpensive to display regardless of mission length or number of shots.
export function activityBins(start, duration) {
  const bins = new Uint32Array(Math.max(1, Math.min(480, Math.ceil(duration / 1000))));
  let processed = 0, peak = 0;
  function index(time) {
    return Math.max(0, Math.min(bins.length - 1, Math.floor((time - start) * bins.length / (duration || 1))));
  }
  return {
    bins, index,
    append(events) {
      for (; processed < events.length; processed++) {
        const event = events[processed];
        if (activityTypes.has(event.type)) peak = Math.max(peak, ++bins[index(event.timeMs)]);
      }
    },
    path() {
      let path = "";
      for (let i = 0; i < bins.length; i++) {
        if (!bins[i]) continue;
        const height = 2 + Math.round(14 * Math.sqrt(bins[i] / peak));
        path += `M${3*i} 16v-${height}h2v${height}Z`;
      }
      return path;
    },
  };
}

export function adjacentMoment(points, time, direction) {
  let i = latest(points, time);
  if (direction > 0) return points[i + 1]?.timeMs;
  while (i >= 0 && points[i].timeMs === time) i--;
  return points[i]?.timeMs;
}

export function playbackTimeline({jump, timeLabel, colorFor, factionLabel}) {
  const track = document.querySelector(".timeline-track");
  const bars = document.getElementById("activityBars");
  const path = bars.querySelector("path");
  const container = document.getElementById("timelineCheckpoints");
  const hint = document.getElementById("timelineHint");
  const previous = document.getElementById("previousMoment");
  const next = document.getElementById("nextMoment");
  const enabled = document.getElementById("timelineCombat");
  let points = [], density, start = 0, duration = 0, deaths = -1, clock = 0, focus = null;
  function update(time) {
    clock = time;
    const back = adjacentMoment(points, time, -1) == null;
    const ahead = adjacentMoment(points, time, 1) == null;
    if (previous.disabled !== back) previous.disabled = back;
    if (next.disabled !== ahead) next.disabled = ahead;
  }
  function step(direction) {
    const time = adjacentMoment(points, clock, direction);
    if (time == null) return;
    let i = latest(points, time);
    // A single death can have a victim and killer tick at the same time.
    // Prefer the focused side at that moment without skipping the other side.
    let point = points[i];
    for (; i >= 0 && points[i].timeMs === time; i--) {
      if (focus && points[i].faction === focus) { point = points[i]; break; }
      if (points[i].kind === "death") point = points[i];
    }
    jump(point);
  }
  previous.onclick = () => step(-1);
  next.onclick = () => step(1);
  function showHint(text, x) {
    hint.textContent = text;
    hint.hidden = false;
    const left = track.getBoundingClientRect().left, width = hint.offsetWidth;
    hint.style.left = Math.max(6-left, Math.min(innerWidth-6-width-left, x-width/2)) + "px";
  }
  track.onpointermove = event => {
    if (!duration || !density || event.pointerType === "touch") return;
    const box = track.getBoundingClientRect();
    const fraction = Math.max(0, Math.min(1, (event.clientX - box.left - 8) / Math.max(1, box.width - 16)));
    const time = start + duration * fraction;
    const count = density.bins[density.index(time)];
    const tick = event.target.closest(".timeline-checkpoint");
    const detail = enabled.checked && count ? ` · ${count} combat event${count === 1 ? "" : "s"}` : "";
    showHint(tick?.getAttribute("aria-label") ?? timeLabel(time) + detail, event.clientX - box.left);
  };
  track.onpointerleave = track.onfocusout = () => { hint.hidden = true; };
  track.onfocusin = event => {
    const tick = event.target.closest(".timeline-checkpoint");
    if (tick) showHint(tick.getAttribute("aria-label"), tick.offsetLeft + 8);
  };
  function setFocus(key) {
    focus = key;
    for (const tick of container.children)
      tick.classList.toggle("muted-unit", !!focus && tick.dataset.faction !== focus);
  }
  return {
    update, step, setFocus,
    reset(from, until) {
      start = from;
      duration = until - from;
      points = [];
      deaths = -1;
      density = activityBins(start, duration);
      bars.setAttribute("viewBox", `0 0 ${density.bins.length * 3} 16`);
      path.removeAttribute("d");
      container.replaceChildren();
      hint.hidden = true;
      update(from);
    },
    render(model, force = false) {
      if (!model || !duration) return;
      const visible = enabled.checked;
      bars.style.display = visible ? "" : "none";
      container.hidden = !visible;
      density.append(model.events);
      if (visible) path.setAttribute("d", density.path());
      if (!force && deaths === model.deaths.length) return;
      deaths = model.deaths.length;
      points = combatCheckpoints(model);
      const fragment = document.createDocumentFragment();
      for (const point of points) {
        const tick = document.createElement("button");
        tick.type = "button";
        tick.className = "timeline-checkpoint " + point.kind;
        tick.style.left = (point.timeMs - start) / duration * 100 + "%";
        tick.dataset.faction = point.faction;
        tick.style.setProperty("--team", colorFor(point.faction));
        const summary = `${timeLabel(point.timeMs)} · ${point.name} · ${point.kind === "kill" ? "Kill" : "Death"} · ${factionLabel(point.faction)}`;
        tick.setAttribute("aria-label", withLocation(summary,point.event,model.hitLocations));
        tick.onclick = () => jump(point);
        fragment.append(tick);
      }
      container.replaceChildren(fragment);
      setFocus(focus);
      update(clock);
    },
  };
}
