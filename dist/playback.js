import { bankMask, prepareWaterLayer } from "./playback-water.mjs?v=water-2";
import { landmarkMinimumScale } from "./playback-symbol-visibility.mjs";
import { recordingCalendar } from "./playback-calendar.mjs";
import { glyph, hydrate, icon } from "./event-controls.mjs";
import { playbackTimeline } from "./playback-timeline.mjs";
import { unitActivity } from "./playback-unit-activity.mjs";
import { withLocation } from "./hit-locations.mjs";
import { playbackControls, reviewPanels } from "./playback-controls.mjs";
import { focusedMap, playerCounts, unitEmphasis, momentLink, readMoment, overlappingUnits, pickUnit } from "./playback-focus.mjs";
import { playbackPreferences } from "./playback-preferences.mjs";
import { TerrainRenderer } from "./playback-terrain-client.mjs?v=water-1";
import { findBuilding, buildingModels, findMapObject } from "./playback-buildings.mjs?v=engine-previews-1";
import {
  buildModel,
  appendRecords,
  latest,
  visibleMapState, allMarkerFactions,
  actorAt,
  actorNameAt, vehicleOccupants,
  shotAt, shotsAtTime,
  position,
  bounds,
  label,
  eventActors,
  eventActorAt,
  factionColor,
} from "./playback-model.mjs";
import { drawMapShapes, mapColor } from "./playback-map.mjs";
import { markerIcon } from "./playback-marker-icons.mjs";
import { drawSovietMarker, sovietMarker } from "./playback-soviet-markers.mjs";
import { vehicleShape } from "./playback-vehicles.mjs?v=engines-1";
import { actorIcon } from "./playback-icons.mjs";
import { unitLabelSize, unitSymbolSize } from "./playback-unit-scale.mjs?v=labels-1";
import { coveredMounts, labelRows, nameColor, placeName } from "./playback-labels.mjs";
import { deadUnitOpacity, drawUnitSymbol } from "./playback-unit-symbol.mjs";
import { drawExplosions } from "./playback-explosions.mjs?v=blasts-1";
import {
  prepareTopography,
  drawTopography,
  contourIntervalForScale,
  prepareMapSymbols,
  drawMapSymbols,
  prepareMapLabels,
  drawMapLabels,
} from "./playback-topography.mjs";
import { recordingBatches } from "./playback-loader.mjs?v=continuity-1";
const $ = (id) => document.getElementById(id),
  canvas = $("map"),
  ctx = canvas.getContext("2d");
const briefingPage = location.pathname.endsWith("/briefing");
hydrate();
const siteMenu = document.querySelector(".quiet-header .pages-toggle");
if (!briefingPage && siteMenu) {
  icon(siteMenu, "menu", "Explore");
  document.querySelector(".review-tools").append(siteMenu.closest(".quiet-header"));
}
if (briefingPage) {
  const toggle = document.querySelector("[data-panel-toggle]");
  $("filterPanel").hidden = false;
  toggle.onclick = () => {
    const closed = document.querySelector(".workspace").classList.toggle("filters-collapsed");
    $("filterPanel").hidden = closed;
    toggle.setAttribute("aria-expanded", String(!closed));
  };
}
const preferences = playbackPreferences();
const panels = reviewPanels(id => {
  if (id === "rosterPanel") renderActors();
  if (id === "activityPanel") renderEvents();
});
const transportControls = playbackControls(document.querySelector('.transport'), document.getElementById('play'));
let mapSymbols = [];
let mapLabels = [];
let naturalImages = {};
let mapAssetsReady = false;
let topography = null;
let terrainData = null;
let powerLines = [];
let recordings = [],
  nextOffset = null,
  model = null,
  summary = null,
  current = null,
  clock = 0,
  playing = false,
  selected = null,
  following = null,
  selectedEvent = null,
  enabled = new Set(),
  eventLimit = 100,
  abort = null;
let keepRecordingFit = true;
let view = { x: 0, z: 0, scale: 1 },
  width = 1,
  height = 1,
  hitActors = [],
  mapImage = null,
  mapConfig = null;
let factions = new Set();
let recordedColors = Object.create(null);
const labelColors = new Map();
let factionNames = new Map();
let focusedFaction = null, pendingMoment = null;
let markerOptionsKey = "", teamOptionsKey = "";
const teamButtons = new Map();
const iconImages = new Map();
const mapGlyphs = new Map();
const unconsciousIcon = { url: "/icons/reforger/lobby-spectator-wounded.png" };
const characterStatusLabels = {
  conscious: "Conscious",
  unconscious: "Unconscious",
  dead: "Dead",
};
function iconImage(icon) {
  if (!icon) return null;
  if (!iconImages.has(icon.url)) {
    const image = new Image();
    image.onload = () => draw();
    image.src = icon.url;
    iconImages.set(icon.url, image);
  }
  const image = iconImages.get(icon.url);
  return image.complete && image.naturalWidth ? image : null;
}
// Cache white role artwork and its subtle edge once, not for every replay frame.
const roleGlyphs = new Map();
function roleGlyph(image) {
  if (!image) return null;
  if (!roleGlyphs.has(image.src)) {
    const mask = document.createElement("canvas");
    mask.width = mask.height = 48;
    const ink = mask.getContext("2d");
    ink.drawImage(image, 0, 0, 48, 48);
    ink.globalCompositeOperation = "source-in";
    ink.fillStyle = "#fff";
    ink.fillRect(0, 0, 48, 48);
    const glyph = document.createElement("canvas");
    glyph.width = glyph.height = 52;
    const paint = glyph.getContext("2d");
    paint.shadowColor = "rgba(16, 23, 15, .8)";
    paint.shadowBlur = 2;
    paint.drawImage(mask, 2, 2);
    roleGlyphs.set(image.src, glyph);
  }
  return roleGlyphs.get(image.src);
}
let loadedUntil = 0;
let buffering = false, bufferWaitMs = 0, bufferStops = 0;
let eventCursor = -2;
const checked = (id) => {
  if (id === "icons" || id === "interpolate") return true;
  if (id === "terrainTrees" || id === "terrainBushes") id = "vegetation";
  if (id === "mapShapes" || id === "mapMarkers") id = "annotations";
  return $(id).checked;
};
const time = (ms) => {
  const s = Math.floor(Math.max(0, ms) / 1000);
  return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`;
};
const displayTime = (t) => time(t - (summary?.fromMs ?? 0));
const showUnitActivity = unitActivity(displayTime,inspectEvent);
const moments = playbackTimeline({timeLabel:displayTime, colorFor, factionLabel:key => factionNames.get(key) || key,
  jump:point => inspectEvent(point.event, point.id)});
async function get(url, signal, maxBytes = 3 * 1024 * 1024, timeout = 15000) {
  const response = await fetch(url, {
    cache: "no-store",
    signal: AbortSignal.any([
      ...(signal ? [signal] : []),
      AbortSignal.timeout(timeout),
    ]),
  });
  if (!response.ok)
    throw Object.assign(new Error(
      `Could not load data (${response.status}).`,
    ), {status: response.status});
  const text = await response.text();
  if (text.length > maxBytes)
    throw new Error("Response exceeded the playback limit.");
  const data = JSON.parse(text);
  const span = Number(response.headers.get("X-GC-Playback-Batches"));
  if (Array.isArray(data?.revisions) && Number.isInteger(span) && span > 1) data.batchSpan = span;
  return data;
}
const calendar = recordingCalendar($("recordingCalendar"), () => list());
let recordingBusy = 0;
function busyRecording() {
  recordingBusy++;
  $("reload").classList.add("refreshing");
  $("retryRecording").disabled = $("reload").disabled = true;
  $("status").classList.remove("recording-error");
  return () => {
    if (--recordingBusy) return;
    $("reload").classList.remove("refreshing");
    $("retryRecording").disabled = $("reload").disabled = false;
  };
}
function recordingTitle(r) {
  return r.missionName?.trim() || "Unnamed mission";
}
function recordingDate(r) {
  const date = new Date(r.startedAt * 1000);
  return Number.isFinite(date.getTime()) ? date.toLocaleString(undefined, {
    year: "numeric", month: "short", day: "numeric", hour: "numeric", minute: "2-digit",
  }) : "";
}
let initialRecordingLink = true;
let appliedRecordingDay = "";
function recordingDateQuery() { return calendar.query(); }

function message(text, error = false, quiet = false) {
  $("status").classList.toggle("quiet", quiet);
  $("recordingStatus").textContent = text;
  $("status").classList.toggle("recording-error", error);
  $("status").textContent = text;
}
function pause() {
  if (playing && !exportJob) update();
  playing = false;
  transportControls.setPlaying(false);
}
function controls(on) {
  if (!on) {
    $("timelineCheckpoints").replaceChildren();
    $("openExport").disabled = true;
    setTimelineBounds(0, 0);
  }
  for (const id of ["play", "timeline", "rewind", "forward", "shareMoment"])
    $(id).disabled = !on;
}
function resetReview() {
  focusedFaction = pendingMoment = selected = following = selectedEvent = null;
  showUnitActivity(null,null);
  resetStack();
  teamOptionsKey = markerOptionsKey = "";
  teamButtons.clear();
  rosterRows.clear();
  eventNodes.clear();
  eventCursor = -2;
  $("teamFocus").replaceChildren();
  $("teamFocus").hidden = true;
  $("selection").hidden = $("moreEvents").hidden = true;
  $("mapFaction").replaceChildren(new Option("All factions", allMarkerFactions));
  $("mapFaction").disabled = true;
  $("recorded-slots").parentElement.hidden = true;
  $("eventData").textContent = "No event selected.";
  for (const id of ["actors", "events", "factions", "mapCoverage", "statistics", "coverage", "shotCoverage", "mapName", "missionReport"])
    $(id).replaceChildren();
  mapCoverageState = undefined;
  moments.setFocus(null);
  closeBuilding();
  mapConfig = mapImage = topography = terrainData = null;
  mapSymbols = []; mapLabels = []; powerLines = []; naturalImages = {};
  mapAssetsReady = false;
  controls(false);
}
async function list(append = false) {
  const finished = busyRecording();
  calendar.setBusy(true);
  $("older").disabled = $("recording").disabled = true;
  try {
    const query = new URLSearchParams(location.search);
    const serverId = initialRecordingLink && query.get("server");
    const recordingId = initialRecordingLink && query.get("recording");
    let selectedSummary;
    if (!append && serverId && recordingId) {
      selectedSummary = await get(`/api/session-data/recordings/${encodeURIComponent(serverId)}/${encodeURIComponent(recordingId)}`);
      const { missionId, startedAt, world } = selectedSummary.metadata ?? {};
      const target = { serverId, recordingId, missionId, startedAt, world };
      calendar.selectTimestamp(startedAt);
      // The session link stays playable even when the calendar listing is unavailable.
      const day = await get(`/api/session-data/recordings?offset=0${recordingDateQuery()}`).catch(() => null);
      const same = item => item.serverId === serverId && item.recordingId === recordingId;
      recordings = [day?.recordings.find(same) ?? target, ...(day?.recordings ?? []).filter(item => !same(item))];
      nextOffset = day?.nextOffset ?? null;
    } else {
      let result = await get(`/api/session-data/recordings?offset=${append ? nextOffset : 0}${recordingDateQuery()}`);
      if (!append && initialRecordingLink && result.recordings.length) {
        calendar.selectTimestamp(result.recordings[0].startedAt);
        result = await get(`/api/session-data/recordings?offset=0${recordingDateQuery()}`);
      }
      recordings = append ? [...recordings, ...result.recordings] : result.recordings;
      nextOffset = result.nextOffset;
    }
    initialRecordingLink = false;
    appliedRecordingDay = calendar.value;
    const old = $("recording").value;
    $("recording").replaceChildren();
    for (const [i, r] of recordings.entries()) {
      const option = document.createElement("option");
      option.value = i;
      option.textContent = recordingTitle(r);
      $("recording").append(option);
    }
    $("older").hidden = nextOffset == null;
    if (append) $("recording").value = old;
    // The date picker can switch missions while a long recording streams.
    else if (recordings.length) void load(recordings[0], selectedSummary);
    else {
      abort?.abort(); pause(); model = null; summary = null; current = null;
      resetReview(); $("mapNotice").hidden = true; $("recordingDate").textContent = ""; $("recording").title = "";
      $("recording").append(new Option("No recordings", ""));
      $("actors").replaceChildren(); $("events").replaceChildren(); draw();
      message("No recordings for these dates.", true);
    }
  } catch (e) {
    calendar.select(appliedRecordingDay);
    message(e.message, true);
  } finally {
    $("older").disabled = false;
    $("recording").disabled = !recordings.length;
    calendar.setBusy(false);
    finished();
  }
}
async function load(recording, selectedSummary) {
  const finished = busyRecording();
  $("mapNotice").hidden = true;
  abort?.abort();
  abort = new AbortController();
  const signal = abort.signal;
  pause();
  wheelZoom = null;
  resetReview();
  model = null;
  summary = null;
  keepRecordingFit = true;
  current = recording;
  $("recording").title = recordingTitle(recording);
  $("recordingDate").textContent = recordingDate(recording);
  if (recording.missionId) {
    const sessionLink = document.createElement("a");
    icon(sessionLink, "report", "View mission report");
    sessionLink.href = "/sessions/" + encodeURIComponent(recording.serverId) + "/" + encodeURIComponent(recording.missionId);
    $("missionReport").replaceChildren(sessionLink);
  }
  preferences.loadUnits(recording.serverId + ":" + recording.recordingId);
  $("symbolCoverage").textContent = "No facility symbols for this world.";
  $("labelCoverage").textContent = "No place labels for this world.";
  $("naturalCoverage").textContent = "No scenery layers loaded.";
  $("terrainCoverage").textContent = "Select a recording.";
  $("shotCoverage").textContent = "Loading shot coverage…";
  $("statistics").textContent = "Loading…";
  enabled = new Set();
  loadedUntil = 0;
  buffering = false;
  bufferWaitMs = bufferStops = 0;
  message("Loading recording details...");
  try {
    draw();
    const base = `/api/session-data/recordings/${recording.serverId}/${recording.recordingId}`;
    const info = selectedSummary ?? await get(base, signal);
    if (signal.aborted) return;
    if (!info.recordCount || !Number.isFinite(info.fromMs) || !Number.isFinite(info.untilMs))
      throw new Error("No recorded events are available yet.");
    const partial = !info.closed || !info.allBatchesPresent || info.status !== "complete";
    const automatic = document.body.hasAttribute("data-aar-render");
    summary = info;
    if (selectedSummary && !automatic) pendingMoment = readMoment(new URLSearchParams(location.search), info);
    const mapReady = loadMap(info, recording, signal);
    recordedColors = Object.assign(Object.create(null), info.metadata?.factionColors);
    labelColors.clear();
    factionNames = new Map();
    for (const faction of info.metadata?.factions ?? []) {
      recordedColors[faction.key] = faction.color;
      factionNames.set(faction.key, faction.name || faction.key);
    }
    const roster = $("recorded-slots");
    if (roster) {
      roster.replaceChildren();
      for (const slot of info.metadata?.slots ?? []) {
        const row = document.createElement("div");
        row.textContent = [factionNames.get(slot.slotFaction) || slot.slotFaction, slot.groupName,
          "Slot " + slot.slotId, slot.slotRole || (slot.rolePrefab && label(slot.rolePrefab))].filter(Boolean).join(" · ");
        roster.append(row);
      }
      roster.parentElement.hidden = !roster.childElementCount;
    }
    const players = Object.entries(info.playerNames ?? {}).map(([identity, name]) => ({identity, name}));
    if (automatic) {
      const rows = [];
      for (const revision of info.revisions) {
        const batch = await get("/render/batches/" + revision, signal, 64 * 1024 * 1024, 60000);
        for (const event of batch) rows.push(event);
      }
      if (rows.length !== info.recordCount) throw new Error("Incomplete replay data.");
      model = buildModel(rows, players, info.fromMs);
      enabled = new Set(model.actors.keys());
      renderFactions();
      renderMapFactions();
      await mapReady;
      await renderVideo(true);
      return;
    }
    clock = info.fromMs;
    loadedUntil = info.fromMs;
    const impacts =
      (info.recordTypes.impact ?? 0) + (info.recordTypes.detonation ?? 0);
    $("shotCoverage").textContent = impacts
      ? `Server shot positions · ${impacts} recorded contacts / detonations`
      : "No recorded impacts · unlinked shots show initial direction only";
    $("coverage").textContent = JSON.stringify(
      {
        status: info.status,
        droppedRecords: info.droppedRecords,
        missingBatches: info.missingBatches,
        sequenceBreaks: info.sequenceBreaks,
        receipts: info.receipts,
        coverage: info.metadata?.coverage,
      },
      null,
      2,
    );
    $("statistics").textContent =
      `Recording event counts\n${JSON.stringify(info.recordTypes, null, 2)}`;
    setTimelineBounds(info.fromMs, info.untilMs);
    eventLimit = 100;
    let nextPanelUpdate = 0;
    let openingFramed = false;
    let loadedCount = 0;
    for await (const part of recordingBatches(info, base, get, signal)) {
      if (signal.aborted) return;
      const first = !model;
      const oldSize = model?.actors.size ?? 0;
      if (first) {
        model = buildModel([], players, info.fromMs);
        if (recording.missionId) void loadHitLocations(recording,model,signal);
      }
      const changesFrame = first || loadedUntil <= clock + 1000;
      appendRecords(model, part.rows);
      loadedUntil = part.until;
      if (buffering && loadedUntil > clock) {
        buffering = false;
        nextPanelUpdate = 0;
      }
      loadedCount = part.count;
      if (oldSize !== model.actors.size) {
        for (const row of part.rows)
          if (row.type === "spawn" && preferences.unitEnabled(row.data.entity)) enabled.add(row.data.entity);
      }
      $("timeline").style.setProperty("--buffered", part.complete ? "100%" : timelinePercent(loadedUntil));
      if (changesFrame) draw();
      if (!first && !part.complete && performance.now() < nextPanelUpdate) continue;
      nextPanelUpdate = performance.now() + 500;
      if (pendingMoment && loadedUntil >= pendingMoment.time &&
          (!pendingMoment.focus || model.playerFactions.has(pendingMoment.focus) || part.complete)) {
        clock = pendingMoment.time;
        if (pendingMoment.view) { view = pendingMoment.view; keepRecordingFit = false; }
        if (model.playerFactions.has(pendingMoment.focus)) {
          focusedFaction = pendingMoment.focus;
          $("annotations").checked = true;
        }
        pendingMoment = null;
      }
      renderMapFactions();
      if (first || $("factions").childElementCount !== model.factions.size) renderFactions(!first);
      renderActors();
      renderEvents();
      moments.render(model, part.complete);
      const openingReady = loadedUntil >= info.fromMs + 1000 && model.actors.size > 0;
      if (keepRecordingFit && (first || (!openingFramed && openingReady) || part.complete)) fit();
      openingFramed ||= openingReady;
      controls(true);
      update();
      message(
        pendingMoment ? `Loading shared moment · ${displayTime(loadedUntil)} / ${displayTime(pendingMoment.time)}`
          : `${partial ? "Partial recording · " : ""}${displayTime(loadedUntil)} / ${time(info.durationMs)} loaded`,
        false, !partial && !pendingMoment && !buffering,
      );
      // Let the browser paint and accept Play while further windows arrive.
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
    const verify = await get(base, signal);
    if (signal.aborted) return;
    const changed = verify.recordCount !== info.recordCount ||
      verify.validatedBatches !== info.validatedBatches ||
      verify.status !== info.status;
    if (changed && !partial)
      throw new Error(
        "Recording changed during loading. Press Reload to retry.",
      );
    message(
      partial
        ? `Partial recording · ${info.recordCount.toLocaleString()} saved events loaded.${changed ? " Updates are available. Press Refresh to load them." : ""}`
        : `${info.recordCount.toLocaleString()} records · fully loaded · ${info.status}`, false, !partial,
    );
    if (document.body.hasAttribute("data-viewer-check")) {
      drawNow();
      const openingMap = visibleMapState(model, $("mapFaction").value, clock);
      const openingFrame = {elapsedMs:clock - info.fromMs, playing, units:hitActors.length,
        markers:openingMap?.markers.length ?? 0, shapes:openingMap?.shapes.length ?? 0,
        firstLayerOffsetsMs:[...model.mapStates.values()].map(rows => rows[0].timeMs - info.fromMs)};
      seek(info.untilMs);
      const identities = new Set(), named = new Set();
      for (const actor of model.actors.values()) for (const {data} of actor.states) {
        if (!data.playerIdentity) continue;
        identities.add(data.playerIdentity);
        if (data.playerName || model.names.get(data.playerIdentity)) named.add(data.playerIdentity);
      }
      const mapLayers = [...model.mapStates].map(([faction, rows]) => ({faction, snapshots:rows.length,
        maxMarkers:rows.reduce((n,r) => Math.max(n,r.data.markers.length),0),
        maxShapes:rows.reduce((n,r) => Math.max(n,r.data.shapes.length),0)}));
      const vehicles = [...model.actors.values()].filter(actor => actor.kind === "vehicle");
      let coveredAtSample = 0;
      for (const mount of vehicles.filter(actor => actor.vehicleModel?.mount)) {
        const time = mount.positions[0]?.timeMs;
        if (time == null) continue;
        const samples = vehicles.map(actor => ({hit:{id:actor.id}, vehicleModel:actor.vehicleModel,
          position:actorAt(model, actor, time, false)?.position})).filter(sample => sample.position);
        coveredAtSample = Math.max(coveredAtSample, coveredMounts(samples, null).size);
      }
      const vehicleLabels = {coveredAtSample, actors:vehicles.length, generic:vehicles.filter(v => v.name === "Vehicle").length,
        humvee:[...new Set(vehicles.map(v => v.name).filter(name => /M1025|M998|HMMWV/i.test(name)))]};
      const maps = await get("/api/playback/maps", signal);
      const ruha = maps.find(m => m.worldSuffix.toLowerCase() === "worlds/ruha.ent");
      let ruhaPreviews;
      if (ruha?.buildings) {
        const catalog = await get(ruha.buildings, signal);
        const keys = Object.keys(catalog.models);
        const images = keys.map(model => buildingModels(catalog, {model})[0]?.image).filter(Boolean);
        const sample = keys.find(key => catalog.models[key].captureMethod === "reforger-screenshot");
        if (sample) {
          const photo = new Image();
          photo.src = buildingModels(catalog, {model:sample})[0].image;
          await photo.decode();
          ruhaPreviews = {models:keys.length, images:images.length, width:photo.naturalWidth, height:photo.naturalHeight};
        }
      }
      const boardings = model.events.filter(row => row.type === "seat" && row.data.vehicle);
      const crewCheck = {occupiedSeatEvents:boardings.length};
      const boarding = boardings.find(row => model.actors.get(row.data.vehicle)?.kind === "vehicle");
      if (boarding) {
        seek(boarding.timeMs);
        selectEntity(boarding.data.vehicle);
        drawNow();
        const occupants = vehicleOccupants(model, selected, clock);
        Object.assign(crewCheck, {occupants:occupants.length, inspectorShowsRider:
          $("selection").textContent.split("\n").includes(actorNameAt(model, model.actors.get(boarding.data.entity), clock)),
          riderMarker:hitActors.some(hit => hit.id === boarding.data.entity),
          vehicleMarker:hitActors.some(hit => hit.id === selected)});
        seek(info.untilMs);
      }
      const recordingFit = {};
      bounds(model, recordingFit);
      $("fit").click();
      Object.assign(recordingFit, {view:{...view}, overviewScale:minimumMapScale(), map:mapConfig?.bounds});
      await fetch("/render/check", {method:"POST", signal, body:JSON.stringify({
        crewCheck, previewCaptionRemoved:!$("buildingInspector").textContent.includes("not this placed instance"),
        openingFrame, recordingFit, players:{recorded:identities.size,named:named.size}, vehicleLabels, mapLayers, ruhaPreviews, loadedCount, playheadMs:clock - info.fromMs, durationMs:info.durationMs,
        colors:Object.fromEntries([...model.factions].map(key => [key, colorFor(key)]))
      })});
      return;
    }
    // Statistics are supplemental and must never hold playback hostage.
    void loadPlayers(recording, signal);
    void mapReady.then(() => { if (!signal.aborted) $("openExport").disabled = !model; });
  } catch (e) {
    if (signal.aborted) return;
    if (document.body.matches("[data-aar-render],[data-viewer-check]")) await fetch("/render/error",{method:"POST",body:e.message});
    pause();
    message(
      (e.name === "TimeoutError"
        ? "The server took too long to respond."
        : e.message) +
        (e.message.includes("Reload") ? "" : " Press Refresh to retry."), true,
    );
    $("shotCoverage").textContent = model
      ? "Partially loaded · see loading status"
      : "Recording could not be loaded";
    if (!model)
      $("statistics").textContent = "Unavailable until the recording loads.";
    controls(!!model);
  } finally { finished(); }
}
let mapManagementAccess;
function mapNotice(world, failed = false, raster = false) {
  $("mapNotice").hidden = false;
  $("mapNoticeTitle").textContent = raster ? "Basic map only" : failed ? "Map could not load" : "Map background missing";
  $("mapNoticeText").textContent = raster
    ? "Terrain detail and building previews are unavailable."
    : failed
    ? "You can still follow units and events. Refresh to retry."
    : "You can still follow units and events. Turn on Grid in Layers for coordinates.";
  if (briefingPage && !raster) $("mapNoticeText").textContent = failed
    ? "Terrain could not load. Reload to retry." : "No map package is available for this mission terrain.";
  const action = $("mapNoticeAction");
  icon(action, "map", failed ? "Manage maps" : "Add map package");
  action.href = "/admin/maps?world=" + encodeURIComponent(world || "");
  mapManagementAccess ??= fetch("/api/admin/maps/access", {cache: "no-store"})
    .then(response => response.ok).catch(() => false);
  void mapManagementAccess.then(allowed => { action.hidden = !allowed; });
}
function hasZarichneOverview(config) {
  return config.bounds?.join(",") === "0,0,4608,4608" &&
    (config.provenance?.sourceFingerprint === "30446a4fc6ad5bbe2feaf3936f8e4b1d9c7ab77f1716cb4533d3ffb8e8ee2aa9" ||
     config.provenance?.topographySha256 === "1ed91529648657f25582597a19d1e5bde583e2dc86f7511bd4e999536b702fad" ||
     config.name?.toLowerCase() === "zarichne");
}

async function loadTerrainDetail(config, signal) {
  const matchesZarichne = hasZarichneOverview(config);
  // Older packages keep all geometry in one file. Recording API limits are
  // smaller than the map importer's 64 MiB per-file limit.
  const readPart = url => get(url, signal, 64 * 1024 * 1024, 60000);
  let data;
  try {
    data = config.details ? await readPart(config.details) : {version: 1, features: []};
    if (Array.isArray(data.parts)) {
      if (data.parts.length > 128) throw new Error("Too many terrain parts");
      const features = [];
      for (let i = 0; i < data.parts.length; i += 3) {
        const parts = await Promise.all(data.parts.slice(i, i + 3).map(readPart));
        for (const part of parts) {
          if (!Array.isArray(part.features) || features.length + part.features.length > 200000)
            throw new Error("Invalid terrain part");
          for (const feature of part.features) features.push(feature);
        }
        signal.throwIfAborted();
        $("terrainCoverage").textContent = `Loading terrain detail… ${Math.min(i + 3, data.parts.length)}/${data.parts.length}`;
      }
      data = {...data, features};
    }
    if (data.version !== 1 || !Array.isArray(data.features) || data.features.length > 200000)
      throw new Error("Unsupported terrain detail");
  } catch (error) {
    if (!matchesZarichne || signal.aborted) throw error;
    data = {version: 1, bounds: config.bounds, features: []};
  }
  if (matchesZarichne) {
    const layers = new Set(data.features.map(f => f.layer));
    if (!layers.has("buildings") || !layers.has("roads")) {
      let supplement;
      try {
        supplement = await get("/maps/zarichne-close-roads.json?v=2", signal, 3 * 1024 * 1024, 60000);
      } catch (error) {
        if (signal.aborted || !data.features.length) throw error;
        return data;
      }
      if (supplement.bounds.join(",") !== config.bounds.join(",")) throw new Error("Overview bounds mismatch");
      const additional = supplement.features.filter(f => !layers.has(f.layer));
      data = {...data, features: data.features.concat(additional), overviewFallback: true};
    }
  }
  return data;
}

async function loadMap(info, recording, signal) {
  try {
    const pending = [];
    // Calibrated maps are optional. Unknown worlds remain an explicitly labelled metric plot.
    const maps = await get("/api/playback/maps", signal);
    if (signal.aborted) return;
    const world = info.metadata?.world ?? recording.world ?? "";
    const config = maps.find((m) =>
      world
        .toLowerCase()
        .replaceAll("\\", "/")
        .endsWith(m.worldSuffix.toLowerCase().replaceAll("\\", "/")),
    ) ?? (info.terrain && maps.find(m => m.name.toLowerCase() === info.terrain.toLowerCase()));
    if (config) {
      mapConfig = config;
      if (briefingPage) fit(config.bounds);
      draw();
      const basic = config.quality === "raster" || !config.details;
      if (basic) mapNotice(world, false, true);
      if (config.symbols) {
        $("symbolCoverage").textContent = "Loading facility symbols…";
        pending.push(get(config.symbols, signal)
          .then((data) => {
            if (signal.aborted) return;
            mapSymbols = prepareMapSymbols(data);
            for (const style of new Set(mapSymbols.map(symbol => symbol.style))) iconImage(style);
            $("symbolCoverage").textContent =
              `${mapSymbols.length} game map symbols`;
            draw();
          })
          .catch(() => {
            if (!signal.aborted)
              $("symbolCoverage").textContent =
                "Facility symbols unavailable. Reload to retry.";
          }));
      }
      if (config.labels) {
        $("labelCoverage").textContent = "Loading place names…";
        pending.push(get(config.labels, signal)
          .then((data) => {
            if (signal.aborted) return;
            mapLabels = prepareMapLabels(data);
            $("labelCoverage").textContent =
              `${mapLabels.length} named locations`;
            draw();
          })
          .catch(() => {
            if (!signal.aborted)
              $("labelCoverage").textContent =
                "Place names unavailable. Reload to retry.";
          }));
      }
      let finishImage;
      pending.push(new Promise(resolve => { finishImage = resolve; }));
      const image = new Image();
      image.onload = () => {
        finishImage();
        if (signal.aborted) return;
        mapConfig = config;
        mapImage = image;
        $("mapName").textContent = config.name;
        draw();
      };
      image.onerror = () => {
        if (signal.aborted) { finishImage(); return; }
        if (config.fallbackImage && image.src !== new URL(config.fallbackImage, location.href).href) {
          image.src = config.fallbackImage;
          mapNotice(world, false, true);
          return;
        }
        finishImage();
        mapNotice(world, true);
        $("mapName").textContent = config.name;
      };
      image.src = config.image;
      if (config.natural) {
        const entries = Object.entries(config.natural);
        const waterKey = config.natural.inlandWater ? "inlandWater" : "ocean";
        const paperBanks = config.provenance?.archivedGround?.preservedWater && config.natural[waterKey];
        let resolveBanks;
        const banksReady = new Promise(resolve => { resolveBanks = resolve; });
        let loaded = 0,
          failed = 0;
        $("naturalCoverage").textContent = "Loading scenery…";
        for (const [layer, url] of entries) {
          const layerImage = new Image();
          const report = () => {
            $("naturalCoverage").textContent = failed
              ? `${loaded}/${entries.length} scenery layers loaded; ${failed} unavailable.`
              : loaded === entries.length
                ? "Static map layers loaded"
                : `Loading scenery… ${loaded}/${entries.length}`;
          };
          let finishLayer;
          pending.push(new Promise(resolve => { finishLayer = resolve; }));
          layerImage.onload = async () => {
            let source = layerImage, preparedBanks = null;
            try {
              if (signal.aborted) return;
              if (layer === "inlandWater" || layer === "ocean") {
                const banks = paperBanks && layer === waterKey ? bankMask(layerImage.naturalWidth, layerImage.naturalHeight) : null;
                source = await prepareWaterLayer(layerImage, signal, banks);
                preparedBanks = banks;
              } else if (layer === "relief" && paperBanks) {
                const banks = await banksReady;
                if (banks) source = await prepareWaterLayer(layerImage, signal, banks, true);
              }
            } catch (error) {
              if (!signal.aborted) console.warn("Using original map layer", layer, error);
            } finally {
              if (layer === waterKey) resolveBanks(preparedBanks);
              finishLayer();
            }
            if (signal.aborted) return;
            naturalImages = {...naturalImages, [layer]: source};
            if (layer === "relief")
              $("mapName").textContent = config.name;
            loaded++;
            report();
            draw();
          };
          layerImage.onerror = () => {
            if (layer === waterKey) resolveBanks(null);
            finishLayer();
            if (signal.aborted) return;
            failed++;
            report();
          };
          layerImage.src = url;
        }
      }
      if (config.details || hasZarichneOverview(config)) {
        $("terrainCoverage").textContent = "Loading terrain detail…";
        try {
          const data = await loadTerrainDetail(config, signal);
          if (signal.aborted) return;
          topography = prepareTopography({ ...data,
            features: data.features.filter(f => f.layer === "buildings" || f.layer === "walls"),
          });
          terrainData = data;

          $("terrainCoverage").textContent = data.overviewFallback ? "Using packaged overview geometry" :
            "Interactive buildings & walls · static terrain layers";
          draw();
        } catch {
          if (!signal.aborted)
            $("terrainCoverage").textContent =
              "Terrain detail unavailable. Reload to retry.";
        }
      } else
        $("terrainCoverage").textContent =
          "No detailed terrain for this world.";
      if (signal.aborted) return;
      const nativeLines = terrainData?.features.filter(feature => feature.layer === "powerlines");
      if (nativeLines?.length) {
        powerLines = prepareTopography({version: 1, features: nativeLines});
      } else {
        pending.push(get("/maps/power-lines.json", signal).then(maps => {
          if (signal.aborted) return;
          const provenance = config.provenance ?? {};
          const sources = [config.image, provenance.sha256, provenance.originalSha256,
            provenance.topographySha256, provenance.sourceFingerprint];
          const match = maps.find(map => map.sources.some(source => sources.includes(source)) &&
            map.bounds.every((value, i) => value === config.bounds?.[i]));
          if (match) {
            powerLines = prepareTopography({version: 1, features: match.features});
            draw();
          }
        }).catch(() => {}));
      }
      await Promise.all(pending);
      if (!signal.aborted) { mapAssetsReady = true; draw(); }
    } else {
      mapNotice(world);
      $("mapName").textContent = "";
      $("terrainCoverage").textContent = "No detailed terrain for this world.";
    }
  } catch {
    if (!signal.aborted) {
      mapNotice(info.metadata?.world ?? recording.world, true);
      $("mapName").textContent = "";
    }
  }
}

async function loadHitLocations(recording, target, signal) {
  const url = "/api/session-data/missions/" + encodeURIComponent(recording.serverId) + "/" +
    encodeURIComponent(recording.missionId) + "/hit-locations";
  try {
    const regions = await get(url, signal);
    if (signal.aborted || target !== model || !regions || !Object.keys(regions).length) return;
    model.hitLocations = regions;
    moments.render(model, true);
    eventNodes.clear();
    $("events").replaceChildren();
    renderEvents();
    update();
  } catch {
    // Archived recordings remain playable without the optional session index.
  }
}

async function loadPlayers(recording, signal) {
  try {
    const players = [];
    let after = null;
    do {
      const page = await get(
        `/api/session-data/missions/${recording.serverId}/${recording.missionId}/players${after ? "?after=" + encodeURIComponent(after) : ""}`,
        signal,
      );
      if (signal.aborted) return;
      players.push(...page.players);
      if (players.length > 10000 || (after && page.nextAfter === after))
        throw new Error("Invalid player pagination.");
      after = page.nextAfter;
    } while (after);
    for (const player of players) if (player.name) model.names.set(player.identity, player.name);
    showUnitActivity(null,null);
    moments.render(model, true);
    eventNodes.clear();
    $("events").replaceChildren();
    $("statistics").textContent +=
      `\n\nMission totals (latest, not seek time)\n${players.map((p) => `${p.name || p.identity}\n${JSON.stringify(p.counters, null, 2)}`).join("\n\n") || "No player statistics received."}`;
    renderActors();
    renderEvents();
    update();
  } catch (e) {
    if (!signal.aborted)
      $("statistics").textContent +=
        "\n\nPlayer statistics could not be loaded. Playback is still available.";
  }
}

function renderMapFactions() {
  const selector = $("mapFaction");
  const keys = [...model.playerFactions];
  const optionKey = JSON.stringify([keys, model.mapStates.size]);
  if (optionKey !== markerOptionsKey) {
    markerOptionsKey = optionKey;
    const layers = [...new Set([...keys, ...model.mapStates.keys()])];
    const options = [new Option("All factions", allMarkerFactions)];
    for (const key of layers) {
      const name = factionNames.get(key) || key || "Shared only";
      options.push(new Option(name, key));
    }
    selector.replaceChildren(...options);
    selector.disabled = !model.mapStates.size;
  }
  const manual = preferences.markerFaction();
  selector.value = focusedFaction ?? (model.mapStates.has(manual) || model.playerFactions.has(manual) ? manual : allMarkerFactions);
  const teams = $("teamFocus");
  const signature = JSON.stringify(keys);
  if (signature !== teamOptionsKey) {
    teamOptionsKey = signature;
    teams.hidden = !keys.length;
    if (keys.length && !teamButtons.size) {
      const all = document.createElement("button");
      all.type = "button";
      all.append(glyph("view"));
      all.title = "Show all factions and markers";
      all.setAttribute("aria-label", all.title);
      all.onclick = () => chooseFaction(null);
      teamButtons.set(null, all);
      teams.append(all);
    }
    for (const key of keys) {
      if (teamButtons.has(key)) continue;
      const button = document.createElement("button");
      button.type = "button";
      button.dataset.faction = key;
      button.style.setProperty("--team", colorFor(key));
      const name = document.createElement("span");
      name.className = "team-name";
      name.textContent = factionNames.get(key) || key;
      const count = document.createElement("span");
      count.className = "team-count";
      button.append(glyph("flag"), name, count);
      button.onclick = () => chooseFaction(focusedFaction === key ? null : key);
      teamButtons.set(key, button);
      teams.append(button);
    }
  }
  for (const [key, button] of teamButtons) {
    const active = key === null ? selector.value === allMarkerFactions : focusedFaction === key;
    button.setAttribute("aria-pressed", String(active));
  }
  moments.setFocus(focusedFaction);
  markCustomFilters();
}
function updateCounts() {
  if (!teamButtons.size) return;
  const counts = playerCounts(model, clock);
  for (const [key, button] of teamButtons) {
    if (!key) continue;
    const count = counts.get(key) ?? 0;
    const label = button.lastElementChild;
    if (label.textContent === String(count)) continue;
    label.textContent = count;
    const name = factionNames.get(key) || key;
    button.title = `Focus ${name} · ${count} living player${count === 1 ? "" : "s"}`;
    button.setAttribute("aria-label", button.title);
  }
}
function chooseFaction(key) {
  if (!model) return;
  pendingMoment = null;
  focusedFaction = key;
  // A flag requests the team's map, even after drawings were switched off.
  $("annotations").checked = true;
  if (!key) preferences.showAllMarkers();
  renderMapFactions();
  update();
}
let mapCoverageState;
let briefingState = null;
const artworkCrops = new WeakMap();
function artworkCrop(image) {
  if (artworkCrops.has(image)) return artworkCrops.get(image);
  const buffer=document.createElement("canvas");
  const w=buffer.width=image.naturalWidth, h=buffer.height=image.naturalHeight;
  const ink=buffer.getContext("2d");
  ink.drawImage(image,0,0);
  const pixels=ink.getImageData(0,0,w,h).data;
  let left=w,top=h,right=-1,bottom=-1;
  for(let y=0;y<h;y++) for(let x=0;x<w;x++) {
    if(!pixels[(y*w+x)*4+3]) continue;
    left=Math.min(left,x);top=Math.min(top,y);right=Math.max(right,x);bottom=Math.max(bottom,y);
  }
  const crop=right>=0?[left,top,right-left+1,bottom-top+1]:[0,0,w,h];
  artworkCrops.set(image,crop);
  return crop;
}
function markerBounds(marker) {
  const [x,y]=screen(marker.position);
  const size=Math.min(2048,Math.max(marker.minSize ?? 0,marker.size*(marker.worldScale?view.scale:1)));
  const icon=markerIcon(marker) ?? actorIcon(marker);
  const image=iconImage(icon);
  if(briefingState && !briefingState.missionMarkers.has(marker)) {
    const vector=briefingState.vectorBounds(marker,icon);
    if(vector) {
      const [, ,w,h]=vector, scale=size/Math.max(w,h);
      return {x,y,w:w*scale,h:h*scale,size,icon};
    }
    if(image) {
      const crop=artworkCrop(image),scale=size/image.naturalWidth;
      return {x,y,w:crop[2]*scale,h:crop[3]*scale,size,crop,icon};
    }
  }
  return {x,y,w:size,h:image?size*image.naturalHeight/image.naturalWidth:size,size,icon};
}
function revealBriefingMarker(marker,panel) {
  const bounds=markerBounds(marker),map=canvas.getBoundingClientRect(),inspector=panel.getBoundingClientRect();
  const radius=Math.hypot(bounds.w,bounds.h)/2+6;
  const right=bounds.y+radius>=inspector.top-map.top && bounds.y-radius<=inspector.bottom-map.top
    ? Math.min(map.width,inspector.left-map.left-6) : map.width;
  const x=Math.max(Math.min(radius,right/2),Math.min(right-radius,bounds.x));
  const y=Math.max(Math.min(radius,map.height/2),Math.min(map.height-radius,bounds.y));
  view.x+=(bounds.x-x)/view.scale;view.z-=(bounds.y-y)/view.scale;
  draw();
}
function drawRecordedMap() {
  const state = briefingState ?? focusedMap(model, focusedFaction, $("mapFaction").value, clock);
  const coverage = state ?? Boolean(model.mapStates.size);
  if (coverage !== mapCoverageState) {
    mapCoverageState = coverage;
    $("mapCoverage").textContent = !model.mapStates.size
      ? "Map layers were not recorded."
      : !state
        ? "Map layers have not arrived at this time."
        : `${state.markers.length} markers · ${state.shapes.length} shapes${state.markers.some((m) => !markerIcon(m) && !actorIcon(m) && !sovietMarker(m)) ? " · some symbols shown generically" : ""}${!state.markersAvailable ? " · shared markers unavailable" : ""}${!state.drawingsAvailable ? " · drawing integration unavailable" : ""}`;
  }
  if (!state) return;
  if (checked("mapShapes"))
    drawMapShapes(ctx, state.shapes, screen, view.scale, width, height);
  if (!checked("mapMarkers")) return;
  for (const marker of state.markers) {
    const {x,y,w,h:markerHeight,size,crop,icon}=markerBounds(marker);
    if (!briefingState) {
      const reach = Math.hypot(w, markerHeight) / 2 + (marker.label ? size * 2.5 : 10);
      if (x < -reach || x > width + reach || y < -reach || y > height + reach) continue;
    }
    const p=[x,y];
    ctx.save();
    ctx.translate(...p);
    ctx.rotate((marker.rotation * Math.PI) / 180);
    ctx.strokeStyle = mapColor(marker.color);
    ctx.fillStyle = mapColor(marker.color);
    if (!state.drawMarker?.(ctx, marker, icon, size)) drawRecordedSymbol(marker, icon, w, markerHeight, crop);
    ctx.restore();
    if (marker.label) {
      ctx.save();
      const fontSize=Math.max(1,Math.round(18*size/48));
      ctx.font=fontSize+"px system-ui";
      ctx.textAlign = "center";
      ctx.translate(...p);
      if(marker.alignText) ctx.rotate(marker.rotation*Math.PI/180);
      ctx.fillStyle = mapColor(marker.textColor ?? marker.color);
      ctx.fillText(marker.label,0,markerHeight/2+fontSize,180*size/48);
      ctx.restore();
    }
  }
  state.drawSelection?.(ctx);
}

function drawRecordedSymbol(marker, icon, size, markerHeight, crop) {
  const image = iconImage(icon);
  const soviet = sovietMarker(marker);
  if (soviet && !icon) {
    drawSovietMarker(ctx, soviet, size);
  } else if (image) {
    // Tint only the icon's alpha; never paint over the existing map canvas.
    const key = icon.url + ":" + marker.color;
    let glyph = mapGlyphs.get(key);
    if (!glyph) {
      glyph = document.createElement("canvas");
      glyph.width = image.naturalWidth;
      glyph.height = image.naturalHeight;
      const paint = glyph.getContext("2d");
      paint.drawImage(image, 0, 0);
      // Group symbols have colored faces and dark interior markings. Tinting
      // their alpha mask alone would erase the role and leave a solid box.
      if (icon.fullColor) {
        if ((marker.color & 0xffffff) !== 0xffffff) {
          paint.globalCompositeOperation = "source-atop";
          paint.globalAlpha = .55;
          paint.fillStyle = mapColor(marker.color | 0xff000000);
          paint.fillRect(0, 0, glyph.width, glyph.height);
        }
      } else {
        paint.globalCompositeOperation = "source-in";
        paint.fillStyle = mapColor(marker.color);
        paint.fillRect(0, 0, glyph.width, glyph.height);
      }
      if (mapGlyphs.size >= 1024)
        mapGlyphs.delete(mapGlyphs.keys().next().value);
      mapGlyphs.set(key, glyph);
    }
    if (icon.fullColor) ctx.globalAlpha *= (marker.color >>> 24) / 255;
    if(crop) ctx.drawImage(glyph,...crop,-size/2,-markerHeight/2,size,markerHeight);
    else ctx.drawImage(
      glyph,
      -size / 2,
      -markerHeight / 2,
      size,
      markerHeight,
    );
  } else {
    ctx.lineWidth = 2;
    ctx.beginPath();
    ctx.moveTo(0, -8);
    ctx.lineTo(8, 0);
    ctx.lineTo(0, 8);
    ctx.lineTo(-8, 0);
    ctx.closePath();
    ctx.stroke();
  }
}

function visible(actor) {
  return (
    enabled.has(actor.id) &&
    factions.has(actor.faction) &&
    checked(
      actor.kind === "player"
        ? "players"
        : actor.kind === "vehicle"
          ? "vehicles"
          : "ai",
    ) &&
    (!actor.dead || checked("dead"))
  );
}
function colorFor(key, dead = false) {
  const color = factionColor(key, recordedColors) ?? "#a0a0a0";
  return dead ? `color-mix(in srgb, ${color} 55%, #808080)` : color;
}
function renderFactions(preserve = false) {
  const previous = factions;
  const known = new Set(
    [...$("factions").querySelectorAll("input[type=checkbox]")].map(
      (input) => input.value,
    ),
  );
  const available = model.factions;
  factions = new Set(
    [...available].filter(
      (key) => preserve && known.has(key) ? previous.has(key) : preferences.factionEnabled(key),
    ),
  );
  $("factions").replaceChildren();
  for (const key of [...available].sort()) {
    const row = document.createElement("div");
    row.className = "faction-row";
    const label = document.createElement("label");
    const check = document.createElement("input");
    check.type = "checkbox";
    check.value = key;
    check.checked = factions.has(key);
    check.onchange = () => {
      check.checked ? factions.add(key) : factions.delete(key);
      preferences.setFaction(key, check.checked);
      renderEvents();
      update();
    };
    label.append(check, document.createTextNode(` ${factionNames.get(key) || key}`));
    const color = document.createElement("span");
    color.className = "faction-swatch";
    color.style.backgroundColor = colorFor(key);
    color.title = Number.isInteger(recordedColors[key]) ? "Recorded game color" : "Faction color not recorded";
    row.append(label, color);
    $("factions").append(row);
  }
}
const rosterRows = new Map();
function renderActors() {
  if ($("rosterPanel").hidden || !model) return;
  const container = $("actors");
  const fragment = document.createDocumentFragment();
  for (const actor of model.actors.values()) {
    if (rosterRows.has(actor.id)) continue;
    const row = document.createElement("div");
    row.className = "actor-row";
    const input = document.createElement("input");
    input.type = "checkbox";
    input.onchange = () => {
      input.checked ? enabled.add(actor.id) : enabled.delete(actor.id);
      preferences.setUnit(actor.id, input.checked);
      renderEvents();
      markCustomFilters();
      draw();
    };
    const button = document.createElement("button");
    button.type = "button";
    const copy = document.createElement("span");
    const title = document.createElement("span");
    title.className = "actor-name";
    const badge = document.createElement("small");
    badge.className = "actor-faction";
    copy.append(title, badge);
    button.append(glyph(actor.kind === "vehicle" ? "car" : "target"), copy);
    button.onclick = () => {
      selectEntity(actor.id);
      if (matchMedia("(max-width: 820px)").matches) panels.close(true);
    };
    row.append(input, button);
    rosterRows.set(actor.id, {row, input, button, badge, title});
    fragment.append(row);
  }
  if (container.firstChild?.nodeType === 3) container.replaceChildren();
  container.append(fragment);
  updateActorList();
}
function updateActorList() {
  if (!model || $("rosterPanel").hidden) return;
  const search = $("search").value.trim().toLowerCase();
  let count = 0;
  for (const [id, {row, input, button, badge, title}] of rosterRows) {
    const actor = model.actors.get(id);
    const state = actorAt(model, actor, clock, false);
    const data = state?.data || actor.spawn.data;
    const name = state?.name ?? actorNameAt(model, actor, clock);
    const faction = state && (factionNames.get(state.faction) || state.faction);
    const subtitle = state ? [faction, data.groupName, state.dead ? "Dead" :
      state.status === "unconscious" ? "Unconscious" : null].filter(Boolean).join(" · ") : "Not present";
    const match = !search || [id, name, subtitle, data.slotRole, state?.faction].join(" ").toLowerCase().includes(search);
    if (row.hidden === match) row.hidden = !match;
    if (!match) continue;
    count++;
    if (input.checked !== enabled.has(id)) input.checked = enabled.has(id);
    if (title.textContent !== name) {
      title.textContent = name;
      input.setAttribute("aria-label", "Show " + name);
      button.title = "Follow " + name;
    }
    if (badge.textContent !== subtitle) badge.textContent = subtitle;
    const color = state ? colorFor(state.faction) : "";
    if (button.style.getPropertyValue("--team") !== color) button.style.setProperty("--team", color);
    button.classList.toggle("muted-unit", !!focusedFaction && state?.faction !== focusedFaction);
    if (button.getAttribute("aria-pressed") !== String(selected === id))
      button.setAttribute("aria-pressed", String(selected === id));
  }
  $("emptyActors").hidden = count > 0;
}
function eventName(row) {
  return withLocation(eventDescription(row),row,model.hitLocations);
}
function eventDescription(row) {
  const d = row.data,
    name = (id) => {
      const actor = model.actors.get(id);
      return actor ? actorNameAt(model, actor, row.timeMs) : id || "unknown";
    };
  if (row.type === "shot" || row.type === "grenade")
    return `${name(d.entity)} · ${row.type}`;
  if (row.type === "seat") {
    if (!d.vehicle) return `${name(d.entity)} left ${name(row.previousVehicle)}`;
    const action = row.previousVehicle === d.vehicle ? "changed seats in" : "boarded";
    return `${name(d.entity)} ${action} ${name(d.vehicle)}`;
  }
  if (row.type === "detonation") return "Detonation";
  if (row.type === "damage")
    return `${name(d.attacker)} → ${name(d.entity)} · ${Number(d.reportedDamage ?? 0).toFixed(1)} reported damage`;
  if (row.type === "death")
    return d.killer
      ? `${name(d.killer)} killed ${name(d.entity)}`
      : `${name(d.entity)} died`;
  return row.type;
}
const eventIcons = {shot:"target", grenade:"blast", damage:"impact", death:"close", seat:"car", detonation:"blast"};
let eventNodes = new Map();
function inspectEvent(row, unit = row.data.entity) {
  following = null;
  resetStack();
  selectedEvent = row;
  eventCursor = -2;
  pause();
  seek(row.timeMs, false);
  closeBuilding();
  const actor = model.actors.get(unit);
  // Recorded damage hit positions can be unset. Focus the recorded victim.
  const p = unit !== row.data.entity || row.type === "damage" || row.type === "seat"
    ? actor && actorAt(model, actor, clock, false)?.position
    : (position(row.data) ?? row.data.origin);
  if (p) {
    keepRecordingFit = false;
    view.x = p[0];
    view.z = p[2];
  }
  selected = unit ?? null;
  $("eventData").textContent = JSON.stringify(row, null, 2);
  if (matchMedia("(max-width: 820px)").matches && panels.open) panels.close(true);
  update();
}
function eventButton(row) {
  const button = document.createElement("button");
  button.type = "button";
  button.className = "event " + row.type;
  button.dataset.time = row.timeMs;
  button.dataset.sequence = row.sequence;
  const stamp = document.createElement("time");
  stamp.textContent = displayTime(row.timeMs);
  const caption = document.createElement("span");
  caption.textContent = eventName(row);
  button.append(stamp, glyph(eventIcons[row.type]), caption);
  button.onclick = () => inspectEvent(row);
  return button;
}
function renderEvents() {
  if (!model || $("activityPanel").hidden) return;
  const categories = new Set([...document.querySelectorAll("[data-event]:checked")].map(x => x.dataset.event));
  const rows = model.activity;
  eventCursor = latest(rows, clock);
  const events = [];
  for (let i = eventCursor; categories.size && i >= 0 && events.length <= eventLimit; i--) {
    const r = rows[i];
    const category = r.type === "seat" ? "seats" : ["shot", "grenade"].includes(r.type) ? "shots" : "combat";
    if (!categories.has(category)) continue;
    const actors = eventActors(r, model);
    if ((r.type === "detonation" && !actors.length) || actors.some(id => {
      const actor = model.actors.get(id);
      const state = actor && eventActorAt(model, actor, r);
      return state && visible(state);
    })) events.push(r);
  }
  // A burst of gunfire usually adds one row. Reuse the remaining buttons so
  // focus and scroll survive, and discard nodes outside the current window.
  const list = $("events");
  const next = new Map();
  if (events.length && list.firstChild?.nodeType === 3) list.replaceChildren();
  for (const row of events.slice(0, eventLimit)) {
    const button = eventNodes.get(row.sequence) ?? eventButton(row);
    button.classList.toggle("active", row === selectedEvent);
    next.set(row.sequence, button);
  }
  for (const [key, button] of eventNodes) if (!next.has(key)) button.remove();
  let sibling = list.firstElementChild;
  for (const button of next.values()) {
    if (button !== sibling) list.insertBefore(button, sibling);
    else sibling = sibling.nextElementSibling;
  }
  eventNodes = next;
  if (!events.length) list.textContent = "No matching activity yet at this time.";
  $("moreEvents").hidden = events.length <= eventLimit;
}
function updateEvents() {
  if ($("activityPanel").hidden) return;
  if (latest(model.activity, clock) !== eventCursor) renderEvents();
}
function setTimelineBounds(start, end) {
  moments.reset(start, end);
  const timeline = $("timeline");
  timeline.min = start;
  timeline.max = end;
  timeline.value = start;
  timeline.style.setProperty("--buffered", "0%");
  timeline.style.setProperty("--played", "0%");
  $("clock").textContent = `0:00 / ${time(end - start)}`;
  timeline.setAttribute("aria-valuetext", $("clock").textContent);
}

function timelinePercent(position) {
  const duration = summary.untilMs - summary.fromMs;
  return duration > 0 ? (position - summary.fromMs) / duration * 100 + "%" : "0%";
}

$("timelineCombat").onchange = () => moments.render(model, true);
let stack = [], stackAnchor = null;
function resetStack() {
  stackAnchor = null;
  stack = [];
  $("unitStack").hidden = true;
}
function showStack() {
  if (selected === null || exportJob) return;
  stack = overlappingUnits(hitActors, stackAnchor ?? selected);
  if (stackAnchor && !stack.includes(selected)) {
    stackAnchor = null;
    stack = overlappingUnits(hitActors, selected);
  }
  const hidden = stack.length < 2;
  if ($("unitStack").hidden !== hidden) $("unitStack").hidden = hidden;
  if (hidden) return;
  const caption = `${stack.indexOf(selected) + 1} of ${stack.length} overlapping units`;
  if ($("stackPosition").textContent !== caption) $("stackPosition").textContent = caption;
}
function cycleStack(direction) {
  if (stack.length < 2) return;
  stackAnchor ??= selected;
  selected = stack[(stack.indexOf(selected) + direction + stack.length) % stack.length];
  if (following) following = selected;
  update();
}
$("previousUnit").onclick = () => cycleStack(-1);
$("nextUnit").onclick = () => cycleStack(1);
function selectEntity(id) {
  resetStack();
  keepRecordingFit = false;
  pendingMoment = null;
  selected = following = id;
  closeBuilding();
  update();
}
function clearEntitySelection() {
  if (selected === null && following === null) return;
  resetStack();
  selected = following = null;
  update();
}
$("clearUnit").onclick = clearEntitySelection;
$("followUnit").onclick = () => {
  following = following ? null : selected;
  update();
};
function seek(t, refreshSidebar = true) {
  if (!summary) return;
  pendingMoment = null;
  clock = Math.max(summary.fromMs, Math.min(loadedUntil, t));
  if (refreshSidebar) update();
  else draw();
}
function update() {
  if (briefingPage) {draw();return;}
  if (!model) return;
  updateActorList();
  updateCounts();
  moments.update(clock);
  $("timeline").value = clock;
  $("timeline").style.setProperty("--played", timelinePercent(clock));
  const stamp = `${displayTime(clock)} / ${time(summary.durationMs)}`;
  if ($("clock").textContent !== stamp) {
    $("clock").textContent = stamp;
    $("timeline").setAttribute("aria-valuetext", stamp);
  }
  updateEvents();
  draw();
  const actor = model.actors.get(selected);
  $("selection").hidden = !actor;
  if (!actor) return;
  const event = selectedEvent;
  const active = event && event.timeMs === clock &&
    (event.data.entity === selected || event.data.killer === selected || event.data.attacker === selected);
  showUnitActivity(model,selected);
  $("unitEvent").hidden = !active;
  if (active) $("unitEvent").textContent = `${displayTime(clock)} · ${eventName(event)}`;
  const state = actorAt(model, actor, clock);
  $("followUnit").setAttribute("aria-pressed", String(following === selected));
  $("followUnit").disabled = !state?.position;
  if (!state) {
    $("unitName").textContent = actorNameAt(model, actor, clock);
    $("unitDetails").textContent = "Not present at this time.";
    return;
  }
  const d = state.data, vehicle = model.actors.get(d.vehicle);
  const crew = state.kind === "vehicle" ? vehicleOccupants(model, state.id, clock) : null;
  const name = [state.name, characterStatusLabels[state.status]].filter(Boolean).join(" · ");
  const details = [
    [factionNames.get(state.faction) || state.faction, d.groupName,
      d.slotId >= 0 ? "Slot " + d.slotId : "", d.slotRole || (d.rolePrefab && label(d.rolePrefab))].filter(Boolean).join(" · "),
    [d.stance != null ? (["Standing", "Crouched", "Prone"][d.stance] ?? "") : "",
      d.vehicle ? (vehicle?.name ?? "In vehicle") : "",
      d.weaponPrefab ? label(d.weaponPrefab) : ""].filter(Boolean).join(" · "),
    [Number.isFinite(state.position?.[1]) ? `Elevation ${state.position[1].toFixed(1)} m` : "",
      Number.isFinite(state.heading) && !state.carrier ? `Heading ${Math.round(state.heading) % 360}°` : ""].filter(Boolean).join(" · "),
    state.engineOn == null ? "" : state.engineOn ? "Engine on" : "Engine off",
    crew ? (crew.length ? [`Occupants (${crew.length})`, ...crew].join("\n") : "No recorded occupants") : "",
    state.gap ? "Recording gap" : "",
  ].filter(Boolean).join("\n");
  if ($("unitName").textContent !== name) $("unitName").textContent = name;
  if ($("unitDetails").textContent !== details) $("unitDetails").textContent = details;
  $("selection").style.setProperty("--team", colorFor(state.faction));
}
function screen(p) {
  return [
    (p[0] - view.x) * view.scale + width / 2,
    height / 2 - (p[2] - view.z) * view.scale,
  ];
}
function world(x, y) {
  return [
    view.x + (x - width / 2) / view.scale,
    0,
    view.z - (y - height / 2) / view.scale,
  ];
}
let cameraTop = 0, cameraBottom = 0;
function measureCamera() {
  if (briefingPage || exportJob) return;
  cameraTop = Math.min(height * .4, document.querySelector(".review-bar").getBoundingClientRect().bottom + 12);
  cameraBottom = Math.min(height * .35, height - document.querySelector(".transport").getBoundingClientRect().top + 12);
}
function minimumMapScale() {
  if (!mapConfig?.bounds || width <= 0 || height <= 0) return 0.01;
  const [left, bottom, right, top] = mapConfig.bounds;
  const margin = Math.min(24, Math.min(width, height) * 0.05);
  return Math.min(30, (width - 2 * margin) / (right - left), (height - cameraTop - cameraBottom - 2 * margin) / (top - bottom));
}
function centerMapOverview(scale = minimumMapScale()) {
  const [left, bottom, right, top] = mapConfig.bounds;
  following = null;
  view = { x: (left + right) / 2, z: (bottom + top) / 2 + (cameraTop - cameraBottom) / (2 * scale), scale };
}
function fit(extent) {
  if (!model) return;
  clearEntitySelection();
  // A cached recording may finish before the first ResizeObserver callback.
  width = canvas.clientWidth;
  height = canvas.clientHeight;
  if (!width || !height) return;
  measureCamera();
  setFittedView(extent ?? bounds(model), minimumMapScale());
}
function setFittedView(b, minimumScale = 0.01) {
  const top = exportJob ? 0 : cameraTop, bottom = exportJob ? 0 : cameraBottom;
  const available = height - top - bottom;
  const scale = Math.min(
    (width - Math.min(exportJob ? 80 : 104, width * .15)) / (b[2] - b[0]),
    (available - Math.min(exportJob ? 170 : 80, available * .15)) / (b[3] - b[1]),
  );
  const fitted = Math.max(minimumScale, Math.min(20, scale));
  view = {
    x: (b[0] + b[2]) / 2,
    z: (b[1] + b[3]) / 2 + (top - bottom) / (2 * fitted),
    scale: fitted,
  };
  draw();
}
let measuredScale;
function updateScale() {
  if (measuredScale === view.scale && !$("mapScale").hidden) return;
  measuredScale = view.scale;
  const target = 96 / view.scale;
  const base = Math.pow(10, Math.floor(Math.log10(target)));
  const metres = (target >= 5 * base ? 5 : target >= 2 * base ? 2 : 1) * base;
  const ruler = $("mapScale");
  ruler.hidden = false;
  ruler.textContent = metres >= 1000 ? metres / 1000 + " km" : metres + " m";
  ruler.style.width = Math.round(metres * view.scale) + "px";
}
let drawRequested = false;
let zoomUntil = 0, zoomPending = false;
let wheelZoom = null;
function draw() { drawRequested = true; }
const terrainRenderer = new TerrainRenderer(() => draw(), error => {
  console.warn("Switching playback terrain to the 2D renderer.", error);
}, canvas, new URLSearchParams(location.search).get("terrain") !== "worker");
function drawNow() {
  if (!width || !height) return;
  if (mapConfig?.bounds && view.scale < minimumMapScale())
    centerMapOverview();
  const target = model?.actors.get(following);
  const tracked = target && actorAt(model, target, clock, checked("interpolate"));
  if (tracked?.position && visible(tracked)) {
    view.x = tracked.position[0];
    view.z = tracked.position[2];
  }
  if (model) updateScale();
  else $("mapScale").hidden = true;
  ctx.clearRect(0, 0, width, height);
  hitActors = [];
  paintTerrain();
  paintRecording();
}
function paintTerrain() {
  const dpr = canvas.width / width;
  const options = Object.fromEntries(["terrainRelief", "terrainWater", "terrainTrees", "terrainBushes",
    "terrainRocks", "terrainRoads", "terrainBuildings", "terrainContours", "terrainPower"].map(k => [k, checked(k)]));
  const contoursInRange = view.scale >= landmarkMinimumScale;
  options.terrainContours &&= contoursInRange;
  if (powerLines.length && !terrainRenderer.residentTerrain?.hasPowerLines) options.terrainPower = false;
  options.sceneryOpacity = Number($("sceneryOpacity").value);
  const interval = contourIntervalForScale(view.scale);
  const contourKey = checked("terrainContours") && !contoursInRange ? "Zoom in to show contours with map symbols."
    : !options.terrainContours ? "Contours hidden."
    : `${interval} m intervals · index every ${interval * 5} m.`;
  if ($("contourKey").textContent !== contourKey) $("contourKey").textContent = contourKey;
  try {
    terrainRenderer.update({mapConfig, mapImage, naturalImages, terrainData, topography, options, assetsReady: mapAssetsReady}, view, width, height, dpr,
      !exportJob && performance.now() < zoomUntil);
    terrainRenderer.paint(ctx, view, width, height, Boolean(exportJob));
  }
  catch(error) {terrainRenderer.fail(error);}
}
const powerLineLayer = new Set(["powerlines"]);
function paintRecording() {
  const requested = clock;
  const gap = model?.gaps.find(g => g.data.reason === "missing-telemetry" &&
    requested > g.data.fromMs && requested < g.data.untilMs);
  try {
    if (gap) clock = gap.data.fromMs;
    paintRecordingAtClock();
  } finally {
    clock = requested;
  }
  if (gap) {
    ctx.save();
    ctx.font = "bold 14px system-ui";
    const text = "Telemetry gap · holding last frame";
    ctx.fillStyle = "#171717";
    const top = exportJob ? 8 : cameraTop;
    ctx.fillRect(8, top, ctx.measureText(text).width + 16, 28);
    ctx.fillStyle = "#fff";
    ctx.fillText(text, 16, top + 19);
    ctx.restore();
  }
}
function paintRecordingAtClock() {
  if (checked("terrainPower") && powerLines.length && !terrainRenderer.residentTerrain?.hasPowerLines)
    drawTopography(ctx, powerLines, view, width, height, powerLineLayer);
  terrainRenderer.paintLabels(ctx, view, width, height);
  if (selectedBuilding?.points && checked("terrainBuildings")) {
    ctx.save();
    ctx.beginPath();
    const points = selectedBuilding.points;
    for (let i=0; i<points.length; i+=2) {
      const p = screen([points[i],0,points[i+1]]);
      if (i) ctx.lineTo(...p); else ctx.moveTo(...p);
    }
    ctx.closePath(); ctx.strokeStyle = "#fff"; ctx.lineWidth = 2; ctx.stroke();
    ctx.restore();
  }
  if (checked("showGrid")) {
    const spacing = Math.pow(10, Math.ceil(Math.log10(65 / view.scale))),
      left = world(0, height),
      right = world(width, 0);
    ctx.strokeStyle = "#afc7a02b";
    ctx.lineWidth = 1;
    ctx.font = "10px system-ui";
    ctx.fillStyle = "#b0bbaa";
    for (
      let x = Math.ceil(left[0] / spacing) * spacing;
      x < right[0];
      x += spacing
    ) {
      const p = screen([x, 0, 0]);
      ctx.beginPath();
      ctx.moveTo(p[0], 0);
      ctx.lineTo(p[0], height);
      ctx.stroke();
      ctx.fillText(x.toFixed(0), p[0] + 3, height - 5);
    }
    for (
      let z = Math.ceil(left[2] / spacing) * spacing;
      z < right[2];
      z += spacing
    ) {
      const p = screen([0, 0, z]);
      ctx.beginPath();
      ctx.moveTo(0, p[1]);
      ctx.lineTo(width, p[1]);
      ctx.stroke();
      ctx.fillText(z.toFixed(0), 3, p[1] - 4);
    }
  }
  if (checked("terrainSymbols"))
    drawMapSymbols(ctx, mapSymbols, view, width, height, iconImage);
  if (checked("terrainLabels"))
    drawMapLabels(ctx, mapLabels, view, width, height);
  if (!model) return;
  drawRecordedMap();
  if (briefingPage) return;
  const woundedBadge = iconImage(unconsciousIcon);
  const worldScale = checked("worldScaleUnits"), showIcon = checked("showActorIcons");
  const showLabels = checked("labels"), face = checked("facing");
  const labels = [];
  const fontSize = unitLabelSize(view.scale);
  const livingLabelSize = !showLabels ? 0 : !showIcon ? 12 : fontSize >= 6 ? Math.max(10, Math.round(fontSize)) : 0;
  const claim = labelRows();
  const batches = {muted:[], normal:[], highlight:[], selected:[]};
  for (const actor of model.actors.values()) {
    if (!enabled.has(actor.id)) continue;
    const state = actorAt(model, actor, clock);
    if (!state?.position || !visible(state)) continue;
    if (state.carrier?.position && visible(state.carrier) && (showIcon || livingLabelSize)) continue;
    const p = screen(state.position);
    if (p[1] < -34 || p[1] > height + 34 || p[0] > width + 34) continue;
    const emphasis = unitEmphasis(state, focusedFaction);
    batches[selected === actor.id ? "selected" : emphasis].push({actor, state, p, emphasis});
  }
  let hovered = null, nearest = Infinity;
  for (const batch of Object.values(batches)) for (const {actor, state, p, emphasis} of batch) {
    const muted = emphasis === "muted";
    const color = muted ? "#a4ada5" : colorFor(state.faction, state.dead);
    if (actor.icon === undefined) actor.icon = state.kind === "vehicle" ? {shape:vehicleShape(state.data)} : actorIcon(state.data);
    const icon = actor.icon;
    const sizing = unitSymbolSize(state.kind, icon, view.scale, worldScale);
    const radius = sizing.radius;
    const hitRadius = Math.max(6, radius + 3);
    const distance = showLabels && showIcon && hoverPoint && !exportJob
      ? (p[0] - hoverPoint.x) ** 2 + (p[1] - hoverPoint.y) ** 2 : Infinity;
    const inspecting = showLabels && !exportJob && (selected === actor.id || distance <= hitRadius ** 2);
    const prominent = emphasis === "highlight" && showLabels && view.scale >= .5;
    const labelSize = inspecting ? 12 : state.dead ? 0 : prominent ? Math.max(11, livingLabelSize) : livingLabelSize;
    // Include the rotated silhouette, facing pointer, selection ring and voice badge.
    const margin = Math.max(radius + 10, 30 * sizing.factor + 2, labelSize);
    if (p[1] < -margin || p[1] > height + margin || p[0] > width + margin) continue;
    if (p[0] < -margin) {
      if (!labelSize) continue;
      ctx.font = `${labelSize}px system-ui`;
      const labelRight = p[0] + (showIcon ? radius + labelSize * (5 / 12) : 0) +
        ctx.measureText(state.name).width + labelSize;
      if (labelRight < 0) continue;
    }
    if (showIcon) {
      if (livingLabelSize || (focusedFaction && showLabels && view.scale >= .5))
        claim([p[0]-radius, p[1]-radius, p[0]+radius, p[1]+radius], true);
      const image = state.kind === "vehicle" ? null : iconImage(icon);
      drawUnitSymbol(ctx, p, state, color, icon, image && state.kind !== "vehicle" && !state.voice ? roleGlyph(image) : null,
        woundedBadge, sizing, face, selected === actor.id, emphasis);
    }
    const hit = {id:actor.id, p, showIcon, hitRadius, radius, elevation:state.position[1]};
    if (distance <= hitRadius ** 2 && distance <= nearest) {
      hovered = hit;
      nearest = distance;
    }
    if (labelSize) {
      if (actor.label?.size !== labelSize || actor.label.name !== state.name) {
        ctx.font = `600 ${labelSize}px system-ui`;
        actor.label = {size:labelSize, name:state.name, width:ctx.measureText(state.name).width};
      }
      if (!labelColors.has(color)) labelColors.set(color, nameColor(color));
      labels.push({vehicleModel:actor.vehicleModel, position:state.position, textWidth:actor.label.width,
        gap:(showIcon ? radius : 0) + labelSize / 3, size:labelSize, name:state.name, dead:state.dead,
        color:labelColors.get(color), hit, muted, inspecting, prominent});
    }
    if (!exportJob && (showIcon || labelSize)) hitActors.push(hit);
  }
  showStack();
  const redundant = coveredMounts(labels, selected);

  ctx.save();
  ctx.textAlign = "left";
  ctx.textBaseline = "middle";
  ctx.strokeStyle = "#131912eb";
  ctx.lineJoin = "round";
  const labelAlpha = ctx.globalAlpha;
  // Reserve space for the inspected unit and the focused side before opponents.
  const priority = label => label.hit === hovered ? 4 : label.hit.id === selected ? 3 : label.prominent ? 2 : label.muted ? 0 : 1;
  labels.sort((a,b) => priority(b) - priority(a));
  for (const label of labels) {
    const inspecting = label.inspecting && (label.hit === hovered || label.hit.id === selected);
    if (!inspecting && (label.dead || redundant.has(label) || (!label.prominent && !livingLabelSize))) continue;
    const placed = placeName(claim, label.hit.p, label.gap, label.textWidth, label.size, width, inspecting || !showIcon);
    if (!placed) continue;
    ctx.globalAlpha = labelAlpha * (label.dead ? deadUnitOpacity : label.muted && !inspecting ? .75 : 1);
    ctx.font = `600 ${label.size}px system-ui`;
    ctx.lineWidth = 3;
    ctx.strokeText(label.name, placed.x, placed.y);
    ctx.fillStyle = inspecting ? "#fff9dc" : label.color;
    ctx.fillText(label.name, placed.x, placed.y);
    label.hit.labelBounds = placed.bounds;
  }
  ctx.restore();
  if (checked("shots"))
    for (const shot of shotsAtTime(model, clock)) {
      const ray = shotAt(shot, clock),
        actor = ray && model.actors.get(ray.actor),
        state = actor && eventActorAt(model, actor, shot.shot);
      if (!ray || !state || !visible(state) || !ray.from || !ray.to) continue;
      const from = screen(ray.from),
        to = screen(ray.to);
      if (shot.shot.type === "grenade") {
        ctx.fillStyle = ray.confirmed ? "#ff624e" : "#ffdd74";
        ctx.beginPath();
        ctx.arc(...from, 4, 0, Math.PI * 2);
        ctx.fill();
        continue;
      }
      ctx.save();
      ctx.globalAlpha *= ray.opacity;
      ctx.strokeStyle = "#ff3030";
      ctx.lineWidth = 1.5;
      ctx.lineCap = "round";
      ctx.beginPath();
      ctx.moveTo(...from);
      ctx.lineTo(...to);
      ctx.stroke();
      ctx.restore();
    }
  if (checked("explosions"))
    drawExplosions(ctx, model.explosions, clock, screen, view.scale, model.shots);
}
function sizeMap() {
  const rect = canvas.getBoundingClientRect(),
    dpr = devicePixelRatio || 1;
  const wasAtOverview = mapConfig?.bounds && !following && view.scale === minimumMapScale();
  width = rect.width;
  height = rect.height;
  measureCamera();
  if (width > 0 && height > 0) {
    if (model && !briefingPage && keepRecordingFit && !selected) setFittedView(bounds(model), minimumMapScale());
    else if (wasAtOverview) centerMapOverview();
  }
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  draw();
}
new ResizeObserver(() => { if (!exportJob) sizeMap(); }).observe(canvas);
let pointer = null, hoverPoint = null, hoverId = null, briefingClick;
const touches = new Map();
function pinchGeometry() {
  const [a,b] = touches.values();
  return {x:(a.x+b.x)/2, y:(a.y+b.y)/2, distance:Math.max(1,Math.hypot(a.x-b.x,a.y-b.y))};
}
function releaseTouch(event) {
  if (!touches.delete(event.pointerId) || touches.size !== 1) return;
  const [[id, point]] = touches;
  pointer = {id, ...point, moved:true};
}
function updateHover(point) {
  if (briefingPage) return;
  hoverPoint = point;
  const id = point ? pickUnit(hitActors, point.x, point.y)?.id ?? null : null;
  if (id === hoverId) return;
  hoverId = id;
  canvas.style.cursor = id ? "pointer" : "";
  if (checked("labels")) draw();
}
function detachCamera() {
  keepRecordingFit = false;
  pendingMoment = null;
  if (!following) return;
  following = null;
  update();
}
canvas.onpointerleave = () => updateHover(null);
canvas.onpointerdown = (e) => {
  if (!briefingPage && e.pointerType === "touch") {
    if (touches.size >= 2) return;
    touches.set(e.pointerId, {x:e.offsetX, y:e.offsetY});
    if (touches.size === 2) {
      canvas.setPointerCapture(e.pointerId);
      pointer = null;
      wheelZoom = null;
      detachCamera();
      return;
    }
  } else if (e.isPrimary === false) return;
  updateHover(null);
  wheelZoom = null;
  pointer = {
    id: e.pointerId,
    x: e.offsetX,
    y: e.offsetY,
    startX: e.offsetX,
    startY: e.offsetY,
    moved: false,
  };
  canvas.setPointerCapture(e.pointerId);
};
canvas.onpointermove = (e) => {
  if (touches.has(e.pointerId)) {
    const before = touches.size === 2 ? pinchGeometry() : null;
    touches.set(e.pointerId, {x:e.offsetX, y:e.offsetY});
    if (before) {
      const after = pinchGeometry();
      zoom(after.distance / before.distance, before.x, before.y);
      view.x -= (after.x - before.x) / view.scale;
      view.z += (after.y - before.y) / view.scale;
      return;
    }
  }
  if (!pointer) {
    if (e.pointerType === "mouse") updateHover({x:e.offsetX, y:e.offsetY});
    return;
  }
  if (pointer.id !== e.pointerId) return;
  pointer.moved ||= Math.hypot(e.offsetX-pointer.startX, e.offsetY-pointer.startY) >= 5;
  if (briefingPage && !pointer.moved) return;
  if (pointer.moved) detachCamera();
  view.x -= (e.offsetX - pointer.x) / view.scale;
  view.z += (e.offsetY - pointer.y) / view.scale;
  pointer.x = e.offsetX;
  pointer.y = e.offsetY;
  draw();
};
let buildingRequest = 0;
let selectedBuilding = null;
const buildingCatalogs = new Map();
function closeBuilding() {
  buildingRequest++;
  selectedBuilding = null;
  draw();
  $("buildingInspector").hidden = true;
  $("buildingImage").hidden = true;
  $("buildingImage").removeAttribute("src");
}
async function inspectBuilding(feature) {
  closeBuilding();
  if (!feature) return;
  selectedBuilding = feature;
  draw();
  const request = buildingRequest, url = mapConfig?.buildings;
  $("buildingInspector").hidden = false;
  $("buildingTitle").textContent = "Map object";
  $("buildingStatus").textContent = "Loading model preview…";
  try {
    if (!url) throw new Error("No catalog");
    if (!buildingCatalogs.has(url)) {
      const pending = get(url).catch(error => { buildingCatalogs.delete(url); throw error; });
      buildingCatalogs.set(url, pending);
    }
    const catalog = await buildingCatalogs.get(url);
    if (request !== buildingRequest) return;
    const models = buildingModels(catalog, feature);
    if (!models.length) throw new Error("No verified match");
    if (models.length !== 1) {
      $("buildingStatus").textContent = "Combined preview needs a fresh map import.";
      return;
    }
    const showModel = (model) => {
    $("buildingTitle").textContent = model.name;
    const image = $("buildingImage");
    image.hidden = true;
    $("buildingStatus").textContent = model.image ? "Loading model preview…" : "No in-game screenshot available.";
    if (!model.image) { image.removeAttribute("src"); return; }
    image.alt = model.name + " — game model preview";
    image.onload = () => {
      if (request !== buildingRequest) return;
      image.hidden = false;
      $("buildingStatus").textContent = "";
    };
    image.onerror = () => {
      if (request !== buildingRequest) return;
      image.hidden = true;
      $("buildingStatus").textContent = "Preview unavailable for this object.";
    };
    image.src = model.image;
    };
    showModel(models[0]);
  } catch {
    if (request === buildingRequest)
      $("buildingStatus").textContent = "Preview unavailable for this object.";
  }
}
$("closeNotice").onclick = () => { $("mapNotice").hidden = true; };
$("closeBuilding").onclick = () => { closeBuilding(); canvas.focus({preventScroll:true}); };
document.addEventListener("keydown", e => {
  if (e.key === "Escape" && !$("buildingInspector").hidden) {
    closeBuilding(); canvas.focus({preventScroll:true});
  }
});
canvas.onpointerup = (e) => {
  releaseTouch(e);
  if (pointer && pointer.id !== e.pointerId) return;
  if (
    pointer && !pointer.moved &&
    Math.hypot(e.offsetX - pointer.startX, e.offsetY - pointer.startY) < 5
  ) {
    if (briefingClick?.(e)) { pointer = null; return; }
    const hit = pickUnit(hitActors, e.offsetX, e.offsetY);
    if (hit) {
      selectEntity(hit.id);
    } else {
      clearEntitySelection();
      const p = world(e.offsetX, e.offsetY);
      const symbol = checked("terrainSymbols") ? findMapObject(mapSymbols,p[0],p[2],view.scale) : null;
      const showWalls = Boolean(terrainRenderer.residentTerrain) || view.scale >= .4;
      inspectBuilding(symbol ?? (checked("terrainBuildings") ? findBuilding(topography, p[0], p[2], view.scale, showWalls) : null));
    }
  }
  pointer = null;
  if (e.pointerType === "mouse" && e.offsetX >= 0 && e.offsetX < width && e.offsetY >= 0 && e.offsetY < height)
    updateHover({x:e.offsetX, y:e.offsetY});
};
canvas.onpointercancel = e => {
  releaseTouch(e);
  if (pointer?.id === e.pointerId) pointer = null;
};
function zoom(factor, x = width / 2, y = height / 2) {
  pendingMoment = null;
  keepRecordingFit = false;
  // Reuse nearby terrain detail during wheel bursts; restore exact detail on settle.
  zoomUntil = performance.now() + 120;
  zoomPending = true;
  const minimum = minimumMapScale();
  const scale = Math.max(minimum, Math.min(30, view.scale * factor));
  if (mapConfig?.bounds && factor < 1 && scale === minimum) {
    centerMapOverview(scale);
    draw();
    return;
  }
  const before = world(x, y);
  view.scale = scale;
  const after = world(x, y);
  view.x += before[0] - after[0];
  view.z += before[2] - after[2];
  draw();
}
canvas.addEventListener(
  "wheel",
  (e) => {
    e.preventDefault();
    const delta = e.deltaY * (e.deltaMode === 1 ? 32 : e.deltaMode === 2 ? height : 1);
    if (!delta) return;
    const factor = Math.exp(-Math.max(-120, Math.min(120, delta)) * Math.log(1.15) / 100);
    const scale = Math.max(minimumMapScale(), Math.min(30, (wheelZoom?.scale ?? view.scale) * factor));
    wheelZoom = {scale, x: e.offsetX, y: e.offsetY};
  },
  { passive: false },
);
$("zoomIn").onclick = () => { wheelZoom = null; zoom(1.5); };
$("zoomOut").onclick = () => { wheelZoom = null; zoom(1 / 1.5); };
$("fit").onclick = () => { pendingMoment = wheelZoom = null; keepRecordingFit = true; fit(); };
$("whole").onclick = () => { pendingMoment = wheelZoom = null; keepRecordingFit = false; fit(mapConfig?.bounds); };
let exportJob = null;
const dialog = $("exportDialog");
const download = $("downloadExport");
function clearDownload() {
  if (download.hasAttribute("href")) URL.revokeObjectURL(download.href);
  download.removeAttribute("href");
  download.hidden = true;
}
function exportEstimate() {
  const speed = $("exportSpeed").valueAsNumber;
  $("exportEstimate").textContent = $("exportSpeed").validity.valid
    ? `Video length ${time((summary.untilMs - summary.fromMs) / speed)} · Up to 20 MB` : "";
}
$("openExport").onclick = () => {
  if (!model || !summary) return;
  wheelZoom = null;
  clearDownload();
  $("exportStatus").textContent = "";
  exportEstimate();
  dialog.showModal();
};
$("exportSpeed").oninput = () => {
  clearDownload();
  $("exportStatus").textContent = "";
  exportEstimate();
};
function dismissExport() {
  if (exportJob) exportJob.abort();
  else dialog.close();
}
$("closeExport").onclick = dismissExport;
dialog.oncancel = e => { e.preventDefault(); dismissExport(); };
dialog.onclose = clearDownload;

$("exportForm").onsubmit = async event => {
  event.preventDefault();
  await renderVideo(false);
};
async function renderVideo(automatic) {
  if (exportJob || !model || (!automatic && $("openExport").disabled)) return;
  exportJob = new AbortController();
  const signal = AbortSignal.any([exportJob.signal, abort.signal]);
  const saved = { clock, view, playing, recording: current };
  const start = summary.fromMs;
  const speed = $("exportSpeed").valueAsNumber;
  const progress = text => { $("exportStatus").textContent = text; };
  clearDownload();
  pause();
  $("exportSpeed").disabled = $("startExport").disabled = true;
  icon($("closeExport"), "close", "Cancel export");
  const output = document.createElement("canvas");
  const background = document.createElement("canvas");
  const paint = output.getContext("2d", { alpha: false });
  try {
    const { exportVideo } = await import("./playback-video.mjs");
    const blob = await exportVideo({
      durationMs: summary.untilMs - start, speed, signal, progress,
      async prepare(w, h) {
        width = canvas.width = background.width = output.width = w;
        height = canvas.height = background.height = output.height = h;
        setFittedView(bounds(model));
        // WebGL drawing buffers are transient. Copy every terrain layer in DOM
        // order immediately after painting, then reuse the fixed background.
        const deadline = performance.now() + 60000;
        while (true) {
          signal.throwIfAborted();
          paintTerrain();
          const status = terrainRenderer.exportStatus();
          if (status === "unavailable")
            throw new Error("Map terrain is unavailable. Reload playback and try again.");
          if (status === "ready") break;
          if (performance.now() >= deadline) throw new Error("Map terrain is still loading. Try exporting again.");
          await new Promise(resolve => setTimeout(resolve, 40));
        }
        const base = background.getContext("2d");
        base.fillStyle = "#192017";
        base.fillRect(0, 0, w, h);
        for (const layer of canvas.parentElement.querySelectorAll(".terrain-canvas"))
          base.drawImage(layer, 0, 0, w, h);
        return output;
      },
      render(elapsed) {
        clock = start + elapsed;
        ctx.clearRect(0, 0, width, height);
        paintRecording();
        paint.drawImage(background, 0, 0);
        paint.drawImage(canvas, 0, 0);
      },
    });
    if (automatic) {
      const receipt = await fetch("/render/video",{method:"POST",body:blob,signal});
      if (!receipt.ok) throw new Error("Could not save rendered replay.");
      return;
    }
    download.href = URL.createObjectURL(blob);
    download.download = `${recordingTitle(current).replace(/[<>:"/\\|?*]/g, "_")} - ${speed}x.mp4`;
    download.hidden = false;
    progress(`Ready · ${(blob.size / 1e6).toFixed(2)} MB`);
    download.focus();
  } catch (error) {
    if (automatic) throw error;
    progress(signal.aborted ? "Export canceled." : error.message);
  } finally {
    exportJob = null;
    sizeMap();
    if (saved.recording === current) {
      clock = saved.clock;
      view = saved.view;
      playing = saved.playing && !document.hidden;
      transportControls.setPlaying(playing);
      update();
    }
    $("exportSpeed").disabled = $("startExport").disabled = false;
    icon($("closeExport"), "close", "Close export");
  }
}
function togglePlayback() {
  if ($("play").disabled || !summary) return;
  pendingMoment = null;
  if (playing) {
    pause();
    return;
  }
  if (clock >= summary.untilMs) seek(summary.fromMs);
  playing = true;
  transportControls.setPlaying(true);
}
$("play").onclick = togglePlayback;
$("rewind").onclick = () => seek(clock - 5000);
$("forward").onclick = () => seek(clock + 5000);
let shareTimeout;
$("shareMoment").onclick = async () => {
  if (!summary || !current) return;
  const url = momentLink(location.origin, current, clock - summary.fromMs, focusedFaction, view);
  const status = $("shareStatus");
  clearTimeout(shareTimeout);
  try {
    await navigator.clipboard.writeText(url);
    status.textContent = "Link copied";
    shareTimeout = setTimeout(() => { status.hidden = true; }, 2500);
  } catch {
    status.textContent = url;
    shareTimeout = setTimeout(() => { status.hidden = true; }, 15000);
  }
  status.hidden = false;
};
document.addEventListener("keydown", (event) => {
  if (briefingPage || dialog.open || $("recordingCalendar").matches(":popover-open")) return;
  if (event.key === "Escape") {
    if (panels.open) panels.close(true);
    else if (selected) clearEntitySelection();
    return;
  }
  if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.isComposing) return;
  const target = event.target;
  // Keep typing and native form controls usable. The timeline itself uses the
  // same five-second shortcuts as the map, without changing playback state.
  if (target instanceof Element && (
    target.closest('[contenteditable]:not([contenteditable="false"]), textarea, select') ||
    (target.closest('input') && target.id !== "timeline") ||
    (event.code === "Space" && target.closest('button, a, summary') && target.id !== "play")
  )) return;
  if ($("play").disabled || !summary) return;
  if (event.code === "Space") {
    event.preventDefault();
    if (!event.repeat) togglePlayback();
  } else if (event.key === "[" || event.key === "]") {
    event.preventDefault();
    moments.step(event.key === "[" ? -1 : 1);
  } else if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
    event.preventDefault();
    seek(clock + (event.key === "ArrowRight" ? 5000 : -5000));
  }
});
let scrubbing = false;
$("timeline").oninput = (e) => {
  seek(Number(e.target.value), false);
  scrubbing = true;
};
$("timeline").onchange = () => { scrubbing = false; update(); };
$("recording").onchange = (e) => load(recordings[Number(e.target.value)]);
$("retryRecording").onclick = $("reload").onclick = () => (current ? load(current) : list());
$("older").onclick = () => list(true);

const filterButton = document.querySelector('[aria-controls="filterPanel"][data-drawer]');
function markCustomFilters() {
  const changed = [...$("filterPanel").querySelectorAll('input[type="checkbox"]')].some(input =>
    input.id ? input.checked !== input.defaultChecked : !input.checked);
  filterButton.classList.toggle("custom-filter", changed || $("sceneryOpacity").value !== "100" ||
    (!!model && enabled.size !== model.actors.size) || (!focusedFaction && $("mapFaction").value !== allMarkerFactions));
}
$("filterPanel").addEventListener("change", markCustomFilters);
$("search").oninput = updateActorList;
$("mapFaction").onchange = () => {
  if (!model) return;
  focusedFaction = null;
  pendingMoment = null;
  renderMapFactions();
  update();
};
$("all").onclick = () => {
  preferences.allUnits(true);
  if (model) enabled = new Set(model.actors.keys());
  markCustomFilters();
  renderActors();
  renderEvents();
  draw();
};
$("none").onclick = () => {
  preferences.allUnits(false);
  enabled.clear();
  markCustomFilters();
  renderActors();
  renderEvents();
  draw();
};
$("resetFilters").onclick = () => {
  preferences.reset();
  draw();
  focusedFaction = null;
  moments.render(model, true);
  if (model) {
    enabled = new Set(model.actors.keys());
    renderFactions();
    renderMapFactions();
    renderActors();
    renderEvents();
    update();
  }
};
$("moreEvents").onclick = () => {
  eventLimit += 100;
  renderEvents();
};
document
  .querySelectorAll("#players,#ai,#vehicles,.event-filters input,#dead")
  .forEach(
    (input) =>
      (input.onchange = () => {
        renderEvents();
        update();
      }),
  );
for (const id of [
  "annotations",
  "vegetation",
  "labels",
  "shots",
  "explosions",
  "facing",
  "showActorIcons",
  "worldScaleUnits",
  "terrainSymbols",
  "terrainLabels",
  "terrainRelief",
  "terrainRocks",
  "sceneryOpacity",
  "terrainRoads",
  "terrainWater",
  "terrainBuildings",
  "terrainContours",
  "terrainPower",
])
  $(id).onchange = update;
$("sceneryOpacity").oninput = draw;
$("showGrid").onchange = draw;
document.addEventListener("visibilitychange", () => {
  if (document.hidden) pause();
});
const timingOutput = $("playbackTiming");
const recordingDetails = timingOutput.closest("details");
let timingIntervals = [], timingRedraws = 0, timingStart = null;
function reportTiming(now, redrawn) {
  if ($("infoPanel").hidden || !recordingDetails.open || document.hidden) {
    timingStart = null;
    return;
  }
  if (timingStart === null) {
    timingStart = now;
    timingIntervals = [];
    timingRedraws = 0;
    return;
  }
  timingIntervals.push(now - previous);
  if (redrawn) timingRedraws++;
  const elapsed = now - timingStart;
  if (elapsed < 1000) return;
  timingIntervals.sort((a, b) => a - b);
  const p95 = timingIntervals[Math.ceil(timingIntervals.length * .95) - 1];
  const renderer = terrainRenderer.residentTerrain ? "WebGL" : terrainRenderer.baked?.frameWorker ? "Worker" :
    terrainRenderer.legacy ? "Legacy terrain" : "Canvas 2D";
  timingOutput.textContent = `${Math.round(1000 * timingRedraws / elapsed)} map redraws/s · ${p95.toFixed(1)} ms p95 browser frame interval · ${renderer} · ${bufferStops} buffer stops (${(bufferWaitMs / 1000).toFixed(1)} s)`;
  timingStart = now;
  timingIntervals.length = 0;
  timingRedraws = 0;
}
document.addEventListener("visibilitychange", () => { timingStart = null; });
let previous = performance.now(), sidebarAt = -Infinity;
function tick(now) {
  transportControls.tick(now);
  const delta = Math.min(now - previous, 250);
  if (wheelZoom && !exportJob) {
    const {scale, x, y} = wheelZoom;
    const distance = Math.log(scale / view.scale);
    const settled = Math.abs(distance) < 0.004;
    if (distance) zoom(settled ? scale / view.scale : Math.exp(distance * (1 - Math.exp(-delta / 35))), x, y);
    if (settled) wheelZoom = null;
  }
  if (scrubbing) {
    scrubbing = false;
    update();
  } else if (playing && summary) {
    const refreshSidebar = now - sidebarAt >= 100;
    if (clock < loadedUntil) seek(clock + delta * Number($("speed").value), refreshSidebar);
    else if (clock < summary.untilMs) bufferWaitMs += delta;
    if (refreshSidebar) sidebarAt = now;
    if (clock >= summary.untilMs) pause();
    else if (clock >= loadedUntil && !buffering) {
      buffering = true;
      bufferStops++;
      message("Buffering · waiting for the next segment...");
    }
  }
  if (zoomPending && now >= zoomUntil) {
    zoomPending = false;
    drawRequested = true;
  }
  const redrawn = drawRequested && !exportJob;
  if (redrawn) {
    drawRequested = false;
    drawNow();
  }
  reportTiming(now, redrawn);
  previous = now;
  requestAnimationFrame(tick);
}
requestAnimationFrame(tick);
if (briefingPage) {
  const {openBriefing} = await import("./event-briefing.mjs");
  briefingClick = await openBriefing({canvas, world, screen, markerBounds, revealMarker:revealBriefingMarker, mapScale:()=>view.scale, setState(state) { briefingState = state; draw(); },
    async loadTerrain(metadata) {
      model = buildModel([], [], 0);
      await loadMap(metadata, {}, new AbortController().signal);
    }});
} else list();
