// Course Control–style: Play primary, More secondary, Trackpad separate.
const LAYOUT = {
  play: ["prev_club", "next_club", "putt_toggle"],
  reads: [
    "heat_map", "green_grid", "pin_indicator", "aim_point",
    "shot_cam", "flyover", "scorecard"
  ],
  practice: [
    "goto_ball", "prev_hole", "next_hole",
    "cam_go_to_ball", "cam_fly_to_ball", "range_finder"
  ],
  camera: [
    "free_look", "vertical_dots", "clear_tracers",
    "hud_toggle", "toggle_ui", "fullscreen"
  ],
  system: [
    "show_shortcuts", "map_zoom_in", "map_zoom_out",
    "line_of_sight", "toggle_grass", "lighting",
    "mute", "sound_on", "fast_forward", "fps",
    "console_short", "console_tall"
  ]
};

const ACCENT = new Set(["mulligan"]);
const DANGER = new Set([]);
const HOLD_CONFIRM_MS = 700;
const HOLD_REPEAT_DELAY_MS = 320;
const HOLD_REPEAT_INTERVAL_MS = 110;

const els = {
  authGate: document.getElementById("authGate"),
  controller: document.getElementById("controller"),
  pinForm: document.getElementById("pinForm"),
  pinInput: document.getElementById("pinInput"),
  authError: document.getElementById("authError"),
  statusChip: document.getElementById("statusChip"),
  profileSelect: document.getElementById("profileSelect"),
  toast: document.getElementById("toast"),
  helpBtn: document.getElementById("helpBtn"),
  helpDialog: document.getElementById("helpDialog"),
  closeHelp: document.getElementById("closeHelp"),
  trackpad: document.getElementById("trackpad"),
  typeInput: document.getElementById("typeInput"),
  sendText: document.getElementById("sendText"),
  surfaceNav: document.getElementById("surfaceNav"),
  board: document.getElementById("board")
};

const state = {
  token: localStorage.getItem("baycontrol_token") || "",
  pin: sessionStorage.getItem("baycontrol_pin") || "",
  ws: null,
  profiles: {},
  activeProfileId: null,
  reconnectTimer: null,
  lastPointer: null,
  surface: "play",
  clips: [],
  clipRoleFilter: "all",
  startFilter: "all",
  selectedClipId: null,
  selectedShotId: null,
  userPinnedClip: false,
  playbackRate: 1,
  analyses: {},
  showBody: true,
  showClub: true,
  swingPoll: null,
  syncing: false
};

function qsToken() {
  return new URLSearchParams(location.search).get("t") || "";
}

function showToast(msg) {
  els.toast.textContent = msg;
  els.toast.classList.remove("hidden");
  clearTimeout(showToast._t);
  showToast._t = setTimeout(() => els.toast.classList.add("hidden"), Math.max(1800, msg.length * 60));
}

function setStatus(text, kind = "ok") {
  els.statusChip.textContent = text;
  els.statusChip.classList.remove("warn", "err");
  if (kind !== "ok") els.statusChip.classList.add(kind);
}

async function authenticate() {
  const token = qsToken() || state.token;
  const pin = state.pin;
  const res = await fetch("/api/auth", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ token, pin })
  });
  const data = await res.json();
  if (!res.ok || !data.ok) {
    const err = new Error("Invalid PIN or token");
    err.unauthorized = true;
    throw err;
  }
  state.token = data.token;
  localStorage.setItem("baycontrol_token", state.token);
  return state.token;
}

function connectWs() {
  const proto = location.protocol === "https:" ? "wss" : "ws";
  const q = state.token
    ? `t=${encodeURIComponent(state.token)}`
    : `pin=${encodeURIComponent(state.pin)}`;
  const ws = new WebSocket(`${proto}://${location.host}/ws?${q}`);
  state.ws = ws;

  ws.addEventListener("open", () => setStatus("Reachable — waiting for sim focus…", "warn"));
  ws.addEventListener("close", () => {
    setStatus("Offline — wrong network or PC asleep?", "err");
    const tipEl = document.getElementById("healthTip");
    if (tipEl) {
      tipEl.textContent = "Use the same Wi‑Fi as the sim PC (not Guest). Check firewall on the PC.";
      tipEl.classList.remove("hidden");
    }
    scheduleReconnect();
  });
  ws.addEventListener("error", () => setStatus("Connection error — check Wi‑Fi / firewall", "err"));
  ws.addEventListener("message", (ev) => {
    try {
      const msg = JSON.parse(ev.data);
      if (msg.type === "status") applyStatus(msg);
      if (msg.type === "shot") renderLastShot(msg.shot);
      if (msg.type === "launch_status") applyLaunchStatus(msg);
      if (msg.type === "clip.ready") onClipReady(msg);
      if (msg.type === "analysis.ready" || msg.type === "analysis.failed") onAnalysisReady(msg);
      if (msg.type === "clip.failed") showToast(msg.error === "no_camera" ? "No swing camera armed" : (msg.error || "Clip failed"));
      if (msg.type === "result" && !msg.ok) showToast(msg.message || "Failed");
    } catch {
      // ignore
    }
  });
}

function scheduleReconnect() {
  clearTimeout(state.reconnectTimer);
  state.reconnectTimer = setTimeout(async () => {
    try {
      await authenticate();
      connectWs();
    } catch (err) {
      if (err.unauthorized) showPinGate();
      else scheduleReconnect();
    }
  }, 1500);
}

function showPinGate() {
  els.authGate.classList.remove("hidden");
  els.controller.classList.add("hidden");
  setStatus("PIN required", "warn");
}

function send(payload) {
  if (!state.ws || state.ws.readyState !== WebSocket.OPEN) {
    showToast("Not connected");
    return;
  }
  state.ws.send(JSON.stringify(payload));
}

function healthKind(code) {
  if (code === "controlling") return "ok";
  if (code === "sim_not_focused" || code === "remote_paused") return "warn";
  return "err";
}

function pick(obj, ...keys) {
  if (!obj) return undefined;
  for (const key of keys) {
    if (obj[key] !== undefined && obj[key] !== null) return obj[key];
  }
  return undefined;
}

function applyStatus(msg) {
  const healthCode = pick(msg, "healthCode", "HealthCode");
  const statusText = pick(msg, "statusText", "StatusText") || "Ready";
  const tip = pick(msg, "tip", "Tip");
  const bookmarkHint = pick(msg, "bookmarkHint", "BookmarkHint");
  const remotePaused = pick(msg, "remotePaused", "RemotePaused");
  const simFocused = pick(msg, "simFocused", "SimFocused");
  const profiles = pick(msg, "profiles", "Profiles");
  const activeProfileId = pick(msg, "activeProfileId", "ActiveProfileId");
  const manualOverrideId = pick(msg, "manualOverrideId", "ManualOverrideId");

  const kind = healthKind(healthCode) || (remotePaused || !simFocused ? "warn" : "ok");
  setStatus(statusText, kind);
  if (tip) {
    els.statusChip.title = tip;
  }

  const lastShot = pick(msg, "lastShot", "LastShot");
  if (lastShot) renderLastShot(lastShot);

  const launch = pick(msg, "launch", "Launch");
  if (launch) applyLaunchStatus({ nova: { state: pick(launch, "nova", "Nova") }, tee: { state: pick(launch, "tee", "Tee") } });

  const tipEl = document.getElementById("healthTip");
  if (tipEl) {
    tipEl.textContent = tip || "";
    tipEl.classList.toggle("hidden", !tip);
  }

  const bookmarkEl = document.getElementById("bookmarkHint");
  if (bookmarkEl && bookmarkHint && !bookmarkEl.dataset.shown) {
    bookmarkEl.textContent = bookmarkHint;
    bookmarkEl.classList.remove("hidden");
    bookmarkEl.dataset.shown = "1";
  }

  // Status arrives every second or so. Rebuilding buttons that have not changed would drop a tap
  // in progress and close an open profile menu.
  const padsKey = JSON.stringify([profiles, activeProfileId]);
  const padsChanged = padsKey !== state.padsKey;
  state.padsKey = padsKey;

  if (!padsChanged) {
    if (document.activeElement !== els.profileSelect) {
      els.profileSelect.value = manualOverrideId || "auto";
    }
  } else if (Array.isArray(profiles)) {
    state.profiles = Object.fromEntries(profiles.map((p) => {
      const id = pick(p, "id", "Id");
      return [id, {
        id,
        displayName: pick(p, "displayName", "DisplayName"),
        actions: pick(p, "actions", "Actions") || {}
      }];
    }).filter(([id]) => !!id));
    els.profileSelect.innerHTML = `<option value="auto">Auto-detect</option>` +
      profiles.map((p) => {
        const id = pick(p, "id", "Id");
        const name = pick(p, "displayName", "DisplayName");
        return `<option value="${id}">${name}</option>`;
      }).join("");
    els.profileSelect.value = manualOverrideId || "auto";
    const firstId = pick(profiles[0], "id", "Id");
    renderAllPads(activeProfileId || firstId);
  } else if (activeProfileId) {
    renderAllPads(activeProfileId);
  }
}

function actionMeta(profileId, actionId) {
  const profile = state.profiles[profileId];
  const actions = pick(profile, "actions", "Actions") || {};
  return actions[actionId] || null;
}

function makeActionButton(profileId, actionId) {
  const meta = actionMeta(profileId, actionId);
  const btn = document.createElement("button");
  btn.type = "button";
  btn.dataset.action = actionId;
  btn.textContent = (meta && (meta.label || meta.Label)) || actionId.replaceAll("_", " ");
  if (!meta) {
    btn.disabled = true;
    btn.title = "Not available in this sim profile";
  }
  if (ACCENT.has(actionId)) btn.classList.add("accent");
  if (DANGER.has(actionId)) btn.classList.add("danger");
  return btn;
}

function renderAllPads(profileId) {
  state.activeProfileId = profileId;

  for (const [group, actions] of Object.entries(LAYOUT)) {
    const host = document.getElementById(`zone-${group}-buttons`);
    if (!host) continue;
    host.innerHTML = "";
    for (const actionId of actions) {
      host.appendChild(makeActionButton(profileId, actionId));
    }
  }

  // Aim / tee / mulligan live in static markup — refresh enabled state + labels.
  document.querySelectorAll(".aim-block [data-action]").forEach((btn) => {
    const id = btn.dataset.action;
    const meta = actionMeta(profileId, id);
    btn.disabled = !meta;
    btn.title = meta ? "" : "Not available in this sim profile";
    if (meta && (meta.label || meta.Label) && !["aim_left", "aim_right", "aim_up", "aim_down"].includes(id)) {
      if (id === "reset_aim") btn.textContent = "Reset";
      else if (id === "mulligan") btn.textContent = meta.label || meta.Label || "Mulligan";
      else if (id === "tee_left") btn.textContent = "Tee ←";
      else if (id === "tee_right") btn.textContent = "Tee →";
    }
  });
}

function fmt(n, digits = 1) {
  if (n === undefined || n === null || Number.isNaN(Number(n))) return "—";
  return Number(n).toFixed(digits);
}

function renderLastShot(shot) {
  if (!shot) return;
  const empty = document.getElementById("shotEmpty");
  const metrics = document.getElementById("shotMetrics");
  const chip = document.getElementById("shotSource");
  if (!empty || !metrics || !chip) return;

  empty.classList.add("hidden");
  metrics.classList.remove("hidden");

  const ball = pick(shot, "ball", "Ball") || {};
  const speed = pick(ball, "speed", "Speed");
  const speedUnit = pick(ball, "speedUnit", "SpeedUnit") || "mph";
  const vla = pick(ball, "vlaDeg", "VlaDeg");
  const hla = pick(ball, "hlaDeg", "HlaDeg");
  const spin = pick(ball, "totalSpinRpm", "TotalSpinRpm");
  const axis = pick(ball, "spinAxisDeg", "SpinAxisDeg");
  const carry = pick(shot, "carry", "Carry");
  const carryUnit = pick(shot, "carryUnit", "CarryUnit") || "";
  const source = pick(shot, "source", "Source") || "—";

  document.getElementById("mSpeed").textContent = `${fmt(speed)} ${speedUnit}`;
  document.getElementById("mVla").textContent = `${fmt(vla)}°`;
  document.getElementById("mHla").textContent = `${fmt(hla)}°`;
  document.getElementById("mSpin").textContent = fmt(spin, 0);
  document.getElementById("mAxis").textContent = `${fmt(axis)}°`;
  document.getElementById("mCarry").textContent = carry == null ? "—" : `${fmt(carry, 0)} ${carryUnit}`.trim();
  chip.textContent = source;
  chip.dataset.source = source;
}

function applyLaunchStatus(msg) {
  const nova = pick(msg, "nova", "Nova");
  const state = typeof nova === "string" ? nova : pick(nova, "state", "State");
  const empty = document.getElementById("shotEmpty");
  const metrics = document.getElementById("shotMetrics");
  if (!empty || (metrics && !metrics.classList.contains("hidden"))) return;

  if (state === "connected" || state === "connecting") {
    empty.textContent = "Waiting for first shot…";
  } else if (state === "searching") {
    empty.textContent = "Nova not found — check Wi‑Fi / power";
  } else if (state === "disabled") {
    empty.textContent = "Nova disabled on the sim PC";
  } else if (state === "error" || state === "disconnected") {
    empty.textContent = "Nova disconnected — keys still work";
  }
}

function setSurface(name) {
  state.surface = name;
  els.surfaceNav.querySelectorAll(".surface-tab").forEach((tab) => {
    const on = tab.dataset.surface === name;
    tab.classList.toggle("active", on);
    tab.setAttribute("aria-pressed", on ? "true" : "false");
  });
  els.board.querySelectorAll(".surface").forEach((panel) => {
    const on = panel.id === `surface-${name}`;
    panel.classList.toggle("active", on);
    panel.hidden = !on;
  });
  if (name === "swings") refreshClips();
}

function authQuery() {
  return state.token
    ? `t=${encodeURIComponent(state.token)}`
    : `pin=${encodeURIComponent(state.pin)}`;
}

async function refreshClips() {
  try {
    const res = await fetch(`/api/clips?limit=40&${authQuery()}`);
    if (!res.ok) return;
    state.clips = await res.json();
    renderSwingList();
    if (!state.selectedShotId && state.clips.length) {
      selectShot(state.clips[0].shotId || state.clips[0].id, false);
    }
  } catch {
    // ignore
  }
}

function onClipReady(msg) {
  const clipId = pick(msg, "clipId", "ClipId");
  const shotId = pick(msg, "shotId", "ShotId");
  if (!clipId) return;
  refreshClips().then(() => {
    if (!state.userPinnedClip) selectShot(shotId || clipId, false);
  });
  showToast("Swing clip ready");
}

function onAnalysisReady(msg) {
  const clipId = pick(msg, "clipId", "ClipId");
  if (!clipId) return;
  const clip = state.clips.find((c) => c.id === clipId);
  if (clip && clip.shotId === state.selectedShotId) {
    loadShotAnalysis(state.selectedShotId);
  }
}

function cameraOrder(role) {
  if (role === "face_on") return 0;
  if (role === "down_the_line") return 1;
  return 2;
}

function shotClips(shotId) {
  return state.clips.filter((c) => (c.shotId || c.id) === shotId);
}

function clipForRole(shotId, role) {
  return shotClips(shotId).find((c) => c.cameraRole === role) || null;
}

function shotPassesFilters(shotId) {
  const clips = shotClips(shotId);
  if (state.clipRoleFilter !== "all" && !clips.some((c) => c.cameraRole === state.clipRoleFilter)) {
    return false;
  }
  if (state.startFilter === "all") return true;
  const hla = clips.map((c) => c.shot && c.shot.ball ? c.shot.ball.hlaDeg : null).find((v) => v !== null && v !== undefined);
  if (hla === undefined || hla === null) return false;
  return state.startFilter === "left" ? hla < -1 : hla > 1;
}

function renderSwingList() {
  const host = document.getElementById("swingList");
  if (!host) return;
  const seen = new Set();
  const shots = [];
  for (const clip of state.clips) {
    const shotId = clip.shotId || clip.id;
    if (seen.has(shotId) || !shotPassesFilters(shotId)) continue;
    seen.add(shotId);
    shots.push(shotId);
  }
  host.innerHTML = "";
  for (const shotId of shots) {
    const clips = shotClips(shotId);
    const first = clips[0];
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "swing-row" + (shotId === state.selectedShotId ? " active" : "");
    const when = first.createdAt ? new Date(first.createdAt).toLocaleTimeString() : "";
    const angles = clips
      .slice()
      .sort((a, b) => cameraOrder(a.cameraRole) - cameraOrder(b.cameraRole))
      .map((c) => c.cameraLabel || c.cameraRole)
      .join(" · ");
    const shot = clips.map((c) => c.shot).find(Boolean);
    const ball = shot && shot.ball ? shot.ball : null;
    const start = ball ? ` · start ${Number(ball.hlaDeg).toFixed(1)}°` : "";
    const carry = shot && shot.carry != null ? ` · ${Math.round(shot.carry)} ${shot.carryUnit || "yd"}` : "";
    btn.innerHTML = `<span>${angles}<br><small>${when}${start}${carry}</small></span><small>${Math.round((first.durationMs || 0) / 100) / 10}s</small>`;
    btn.addEventListener("click", () => selectShot(shotId, true));
    host.appendChild(btn);
  }
  if (!shots.length) {
    host.innerHTML = state.clips.length
      ? `<p class="zone-sub">No swings match this filter.</p>`
      : `<p class="zone-sub">No clips yet — hit a shot with cameras armed on the sim PC.</p>`;
  }
}

function videoUrl(id) {
  return `/api/clips/${encodeURIComponent(id)}/video?${authQuery()}`;
}

function setPane(paneId, videoId, clip) {
  const pane = document.getElementById(paneId);
  const video = document.getElementById(videoId);
  if (!pane || !video) return;
  const show = !!clip && (state.clipRoleFilter === "all" || state.clipRoleFilter === clip.cameraRole);
  pane.classList.toggle("hidden", !show);
  if (!show) {
    video.removeAttribute("src");
    video.load();
    return;
  }
  const next = videoUrl(clip.id);
  if (video.getAttribute("src") !== next) {
    video.src = next;
  }
  video.playbackRate = state.playbackRate;
}

function selectShot(shotId, pinned) {
  state.selectedShotId = shotId;
  state.userPinnedClip = !!pinned;
  const face = clipForRole(shotId, "face_on");
  const dtl = clipForRole(shotId, "down_the_line");
  const other = shotClips(shotId).find((c) => c.cameraRole !== "face_on" && c.cameraRole !== "down_the_line");
  state.selectedClipId = (face || dtl || other || {}).id || null;
  setPane("paneFace", "swingFace", face || (!dtl ? other : null));
  setPane("paneDtl", "swingDtl", dtl);
  const stage = document.getElementById("swingStage");
  if (stage) stage.classList.toggle("dual", !!(face && dtl && state.clipRoleFilter === "all"));
  const meta = document.getElementById("swingMeta");
  const impactClip = face || dtl || other;
  if (meta && impactClip) {
    meta.textContent = `Impact @ ${Math.round((impactClip.impactOffsetMs || 3000) / 100) / 10}s · lines draw after tracking finishes`;
  }
  renderShotNumbers(impactClip);
  renderSwingList();
  loadShotAnalysis(shotId);
  seekSwing((impactClip && impactClip.impactOffsetMs ? impactClip.impactOffsetMs : 3000) / 1000, false);
}

function renderShotNumbers(clip) {
  const host = document.getElementById("swingShot");
  if (!host) return;
  const shot = clip && clip.shot;
  if (!shot || !shot.ball) {
    host.hidden = true;
    host.innerHTML = "";
    return;
  }
  const ball = shot.ball;
  const cells = [
    ["Speed", `${Number(ball.speed).toFixed(1)} ${ball.speedUnit || "mph"}`],
    ["VLA", `${Number(ball.vlaDeg).toFixed(1)}°`],
    ["HLA", `${Number(ball.hlaDeg).toFixed(1)}°`],
    ["Spin", `${Math.round(ball.totalSpinRpm)}`],
    ["Axis", `${Number(ball.spinAxisDeg).toFixed(1)}°`],
    ["Carry", shot.carry != null ? `${Math.round(shot.carry)} ${shot.carryUnit || "yd"}` : "—"]
  ];
  host.hidden = false;
  host.innerHTML = cells.map(([label, value]) => `<div class="metric"><span class="metric-val">${value}</span><span class="metric-lbl">${label}</span></div>`).join("");
}

async function loadShotAnalysis(shotId) {
  const clips = shotClips(shotId);
  let pending = false;
  for (const clip of clips) {
    try {
      const res = await fetch(`/api/clips/${encodeURIComponent(clip.id)}/analysis?${authQuery()}`);
      if (!res.ok) continue;
      const analysis = await res.json();
      state.analyses[clip.id] = analysis;
      if (!analysis || analysis.status === "pending" || analysis.status === "none") pending = true;
    } catch {
      pending = true;
    }
  }
  renderAnalysisUi();
  drawSwingOverlays();
  clearTimeout(state.swingPoll);
  if (pending && state.selectedShotId === shotId) {
    state.swingPoll = setTimeout(() => loadShotAnalysis(shotId), 1200);
  }
}

function currentAnalyses() {
  return shotClips(state.selectedShotId).map((c) => state.analyses[c.id]).filter(Boolean);
}

function renderAnalysisUi() {
  const phasesHost = document.getElementById("swingPhaseTabs");
  const metricsHost = document.getElementById("swingMetrics");
  const analyses = currentAnalyses();
  const ready = analyses.find((a) => a.status === "ready" && a.phases && a.phases.length);
  if (phasesHost) {
    phasesHost.innerHTML = "";
    const phases = ready ? ready.phases : [];
    for (const phase of phases) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "speed-tab";
      btn.textContent = phase.label || phase.name;
      btn.addEventListener("click", () => seekSwing((phase.timeMs || 0) / 1000, true));
      phasesHost.appendChild(btn);
    }
  }
  if (!metricsHost) return;
  if (!analyses.length) {
    metricsHost.textContent = "";
    return;
  }
  if (analyses.some((a) => a.status === "pending")) {
    metricsHost.textContent = "Tracking body and club head…";
    return;
  }
  const lines = [];
  for (const analysis of analyses) {
    if (analysis.status === "failed") {
      lines.push(analysis.error || "Tracking failed.");
      continue;
    }
    const m = analysis.metrics || {};
    const role = analysis.cameraRole === "down_the_line" ? "DTL" : analysis.cameraRole === "face_on" ? "Face-on" : "Clip";
    if (m.phasesFromPose && m.tempoRatio != null) lines.push(`${role} tempo ${Number(m.tempoRatio).toFixed(1)}:1`);
    if (m.headMovePct != null) lines.push(`${role} head move ${Math.round(m.headMovePct)}% of shoulder width`);
    if (m.spineChangeDeg != null) lines.push(`${role} spine change ${Number(m.spineChangeDeg).toFixed(1)}°`);
    if (m.clubTrackPct != null) lines.push(`${role} club head tracked ${Math.round(m.clubTrackPct)}%`);
  }
  metricsHost.innerHTML = lines.map((line) => `<div>${line}</div>`).join("");
}

function swingVideos() {
  return ["swingFace", "swingDtl"]
    .map((id) => document.getElementById(id))
    .filter((video) => video && video.getAttribute("src"));
}

function masterVideo() {
  const videos = swingVideos();
  return videos[0] || null;
}

function seekSwing(seconds, pause) {
  for (const video of swingVideos()) {
    video.playbackRate = state.playbackRate;
    if (pause) video.pause();
    const apply = () => {
      try { video.currentTime = Math.max(0, seconds); } catch { /* ignore */ }
      drawSwingOverlays();
    };
    if (video.readyState >= 1) apply();
    else video.addEventListener("loadedmetadata", apply, { once: true });
  }
  const play = document.getElementById("swingPlay");
  if (play && pause) play.textContent = "Play";
}

function stepSwing(direction) {
  const analysis = currentAnalyses().find((a) => a.fps);
  const fps = analysis && analysis.fps ? analysis.fps : 150;
  const master = masterVideo();
  if (!master) return;
  seekSwing(master.currentTime + direction / fps, true);
}

function syncSwingVideos() {
  if (state.syncing) return;
  const master = masterVideo();
  if (!master) return;
  state.syncing = true;
  for (const video of swingVideos()) {
    if (video === master) continue;
    if (Math.abs(video.currentTime - master.currentTime) > 0.04) {
      try { video.currentTime = master.currentTime; } catch { /* ignore */ }
    }
    if (!master.paused && video.paused) video.play().catch(() => {});
    if (master.paused && !video.paused) video.pause();
    video.playbackRate = state.playbackRate;
  }
  state.syncing = false;
  drawSwingOverlays();
}

function contentRect(video) {
  const width = video.clientWidth;
  const height = video.clientHeight;
  const vw = video.videoWidth || width;
  const vh = video.videoHeight || height;
  const scale = Math.min(width / vw, height / vh);
  const drawW = vw * scale;
  const drawH = vh * scale;
  return {
    x: (width - drawW) / 2,
    y: (height - drawH) / 2,
    w: drawW,
    h: drawH
  };
}

function nearestFrame(analysis, timeMs) {
  if (!analysis || !analysis.frames || !analysis.frames.length) return null;
  let best = analysis.frames[0];
  let delta = Math.abs(best.timeMs - timeMs);
  for (const frame of analysis.frames) {
    const d = Math.abs(frame.timeMs - timeMs);
    if (d < delta) {
      best = frame;
      delta = d;
    }
  }
  return best;
}

function drawPane(videoId, canvasId, clip) {
  const video = document.getElementById(videoId);
  const canvas = document.getElementById(canvasId);
  if (!video || !canvas || !clip) return;
  const rect = canvas.getBoundingClientRect();
  const dpr = window.devicePixelRatio || 1;
  canvas.width = Math.max(1, Math.round(rect.width * dpr));
  canvas.height = Math.max(1, Math.round(rect.height * dpr));
  const ctx = canvas.getContext("2d");
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, rect.width, rect.height);
  const analysis = state.analyses[clip.id];
  if (!analysis || analysis.status !== "ready") return;
  const box = contentRect(video);
  const timeMs = video.currentTime * 1000;
  const map = (x, y) => [box.x + x * box.w, box.y + y * box.h];

  if (state.showClub && analysis.clubPath) {
    ctx.lineWidth = 2;
    ctx.strokeStyle = "rgba(240, 199, 94, 0.95)";
    ctx.beginPath();
    let drawing = false;
    let prev = null;
    for (const sample of analysis.clubPath) {
      if (sample.timeMs > timeMs) break;
      if (prev && sample.timeMs - prev.timeMs > 80) drawing = false;
      const [x, y] = map(sample.x, sample.y);
      if (!drawing) {
        ctx.moveTo(x, y);
        drawing = true;
      } else {
        ctx.lineTo(x, y);
      }
      prev = sample;
    }
    ctx.stroke();
    if (prev) {
      const [x, y] = map(prev.x, prev.y);
      ctx.fillStyle = "#f0c75e";
      ctx.beginPath();
      ctx.arc(x, y, 4, 0, Math.PI * 2);
      ctx.fill();
    }
  }

  if (!state.showBody) return;
  const frame = nearestFrame(analysis, timeMs);
  if (!frame || !frame.joints) return;
  const joints = frame.joints;
  const bones = [[5, 7], [7, 9], [6, 8], [8, 10], [5, 6], [5, 11], [6, 12], [11, 12], [11, 13], [13, 15], [12, 14], [14, 16]];
  ctx.lineWidth = 2;
  ctx.strokeStyle = "rgba(125, 206, 160, 0.95)";
  for (const [a, b] of bones) {
    if (!joints[a] || !joints[b] || joints[a].score < 0.25 || joints[b].score < 0.25) continue;
    const [x1, y1] = map(joints[a].x, joints[a].y);
    const [x2, y2] = map(joints[b].x, joints[b].y);
    ctx.beginPath();
    ctx.moveTo(x1, y1);
    ctx.lineTo(x2, y2);
    ctx.stroke();
  }
  const mid = (a, b) => {
    if (!joints[a] || !joints[b] || joints[a].score < 0.25 || joints[b].score < 0.25) return null;
    return map((joints[a].x + joints[b].x) / 2, (joints[a].y + joints[b].y) / 2);
  };
  const shoulders = mid(5, 6);
  const hips = mid(11, 12);
  if (shoulders && hips) {
    ctx.strokeStyle = "rgba(240, 199, 94, 0.9)";
    ctx.beginPath();
    ctx.moveTo(shoulders[0], shoulders[1]);
    ctx.lineTo(hips[0], hips[1]);
    ctx.stroke();
  }
  if (joints[0] && joints[0].score >= 0.25) {
    const [x, y] = map(joints[0].x, joints[0].y);
    ctx.strokeStyle = "rgba(238, 246, 234, 0.9)";
    ctx.beginPath();
    ctx.arc(x, y, 8, 0, Math.PI * 2);
    ctx.stroke();
  }
}

function drawSwingOverlays() {
  if (!state.selectedShotId) return;
  const face = clipForRole(state.selectedShotId, "face_on") || shotClips(state.selectedShotId).find((c) => c.cameraRole !== "down_the_line");
  const dtl = clipForRole(state.selectedShotId, "down_the_line");
  drawPane("swingFace", "overlayFace", face);
  drawPane("swingDtl", "overlayDtl", dtl);
}

async function requestReview() {
  const host = document.getElementById("swingReview");
  const btn = document.getElementById("swingReviewBtn");
  if (!state.selectedShotId || !host) return;
  if (btn) btn.disabled = true;
  host.hidden = false;
  host.innerHTML = "<p>Writing a review from the shot numbers and camera measurements…</p>";
  try {
    const res = await fetch(`/api/shots/${encodeURIComponent(state.selectedShotId)}/review?${authQuery()}`, { method: "POST" });
    if (!res.ok) throw new Error("Review failed");
    const review = await res.json();
    const observations = (review.observations || []).map((line) => `<li>${line}</li>`).join("");
    const limits = (review.limits || []).map((line) => `<li>${line}</li>`).join("");
    host.innerHTML = `<h3>${review.headline || "Swing review"}</h3>
      <p>${review.primary || ""}</p>
      <p>${review.why || ""}</p>
      <p><strong>Try next:</strong> ${review.tryNext || ""}</p>
      <ul>${observations}</ul>
      <ul>${limits}</ul>`;
  } catch (err) {
    host.innerHTML = `<p>${err.message || "Review failed"}</p>`;
  } finally {
    if (btn) btn.disabled = false;
  }
}

function fireAction(btn) {
  if (!btn || btn.disabled) return;
  btn.classList.add("pressed");
  setTimeout(() => btn.classList.remove("pressed"), 120);
  btn.blur();
  send({ type: "action", action: btn.dataset.action });
}

function bindHoldRepeat(btn) {
  let delayTimer = null;
  let intervalTimer = null;
  let armed = false;

  const clear = () => {
    armed = false;
    clearTimeout(delayTimer);
    clearInterval(intervalTimer);
    delayTimer = null;
    intervalTimer = null;
  };

  const start = (e) => {
    if (btn.disabled) return;
    e.preventDefault();
    armed = true;
    fireAction(btn);
    delayTimer = setTimeout(() => {
      if (!armed) return;
      intervalTimer = setInterval(() => {
        if (!armed) return;
        fireAction(btn);
      }, HOLD_REPEAT_INTERVAL_MS);
    }, HOLD_REPEAT_DELAY_MS);
  };

  btn.addEventListener("pointerdown", start);
  btn.addEventListener("pointerup", clear);
  btn.addEventListener("pointercancel", clear);
  btn.addEventListener("pointerleave", clear);
  btn.addEventListener("lostpointercapture", clear);
  // On the sim PC the first press brings the sim in front, so the release never reaches this page.
  window.addEventListener("blur", clear);
}

function bindHoldConfirm(btn) {
  let raf = null;
  let started = false;

  const clear = () => {
    if (raf !== null) cancelAnimationFrame(raf);
    raf = null;
    started = false;
    btn.classList.remove("holding");
    btn.style.removeProperty("--hold");
  };

  btn.addEventListener("pointerdown", (e) => {
    if (btn.disabled) return;
    e.preventDefault();
    clear();
    started = true;
    btn.classList.add("holding");
    const t0 = performance.now();
    const tick = (now) => {
      if (!started) return;
      const p = Math.min(1, (now - t0) / HOLD_CONFIRM_MS);
      btn.style.setProperty("--hold", `${p * 100}%`);
      if (p < 1) {
        raf = requestAnimationFrame(tick);
      } else {
        clear();
        fireAction(btn);
      }
    };
    raf = requestAnimationFrame(tick);
  });

  btn.addEventListener("pointerup", clear);
  btn.addEventListener("pointercancel", clear);
  btn.addEventListener("pointerleave", clear);
}

function bindUi() {
  els.surfaceNav.addEventListener("click", (ev) => {
    const tab = ev.target.closest(".surface-tab");
    if (!tab) return;
    setSurface(tab.dataset.surface);
  });

  const roleTabs = document.getElementById("swingRoleTabs");
  if (roleTabs) {
    roleTabs.addEventListener("click", (ev) => {
      const tab = ev.target.closest(".role-tab");
      if (!tab) return;
      state.clipRoleFilter = tab.dataset.role;
      roleTabs.querySelectorAll(".role-tab").forEach((t) => t.classList.toggle("active", t === tab));
      renderSwingList();
      if (state.selectedShotId) selectShot(state.selectedShotId, state.userPinnedClip);
    });
  }

  const filterTabs = document.getElementById("swingFilterTabs");
  if (filterTabs) {
    filterTabs.addEventListener("click", (ev) => {
      const tab = ev.target.closest(".speed-tab");
      if (!tab) return;
      state.startFilter = tab.dataset.filter || "all";
      filterTabs.querySelectorAll(".speed-tab").forEach((t) => t.classList.toggle("active", t === tab));
      renderSwingList();
    });
  }

  for (const id of ["swingFace", "swingDtl"]) {
    const video = document.getElementById(id);
    if (!video) continue;
    video.addEventListener("loadedmetadata", () => {
      video.playbackRate = state.playbackRate;
      const portrait = video.videoHeight > video.videoWidth;
      video.classList.toggle("portrait", portrait);
      video.closest(".swing-frame")?.classList.toggle("portrait", portrait);
      drawSwingOverlays();
    });
    video.addEventListener("timeupdate", syncSwingVideos);
    video.addEventListener("seeked", drawSwingOverlays);
    video.addEventListener("error", () => {
      const err = video.error;
      const meta = document.getElementById("swingMeta");
      if (!err || !meta) return;
      const detail = err.message ? `: ${err.message}` : "";
      meta.textContent = `Playback error (code ${err.code})${detail}`;
    });
  }

  const playBtn = document.getElementById("swingPlay");
  if (playBtn) {
    playBtn.addEventListener("click", () => {
      const videos = swingVideos();
      if (!videos.length) return;
      const paused = videos[0].paused;
      for (const video of videos) {
        video.playbackRate = state.playbackRate;
        if (paused) video.play().catch(() => {});
        else video.pause();
      }
      playBtn.textContent = paused ? "Pause" : "Play";
    });
  }
  document.getElementById("swingPrevFrame")?.addEventListener("click", () => stepSwing(-1));
  document.getElementById("swingNextFrame")?.addEventListener("click", () => stepSwing(1));
  document.getElementById("swingImpact")?.addEventListener("click", () => {
    const clip = shotClips(state.selectedShotId)[0];
    seekSwing(((clip && clip.impactOffsetMs) || 3000) / 1000, true);
  });
  document.getElementById("swingReviewBtn")?.addEventListener("click", requestReview);

  const overlayTabs = document.getElementById("swingOverlayTabs");
  if (overlayTabs) {
    overlayTabs.addEventListener("click", (ev) => {
      const tab = ev.target.closest(".speed-tab");
      if (!tab) return;
      if (tab.dataset.overlay === "body") state.showBody = !state.showBody;
      if (tab.dataset.overlay === "club") state.showClub = !state.showClub;
      tab.classList.toggle("active", tab.dataset.overlay === "body" ? state.showBody : state.showClub);
      drawSwingOverlays();
    });
  }

  const speedTabs = document.getElementById("swingSpeedTabs");
  if (speedTabs) {
    speedTabs.addEventListener("click", (ev) => {
      const tab = ev.target.closest(".speed-tab");
      if (!tab) return;
      const rate = Number(tab.dataset.speed) || 1;
      state.playbackRate = rate;
      speedTabs.querySelectorAll(".speed-tab").forEach((t) => t.classList.toggle("active", t === tab));
      for (const video of swingVideos()) video.playbackRate = rate;
    });
  }

  window.addEventListener("resize", drawSwingOverlays);

  // Regular taps (exclude hold-repeat / hold-confirm — those manage their own fire).
  els.board.addEventListener("click", (ev) => {
    const btn = ev.target.closest("[data-action]");
    if (!btn || btn.disabled) return;
    if (btn.classList.contains("hold-repeat") || btn.classList.contains("hold-confirm")) {
      ev.preventDefault();
      return;
    }
    ev.preventDefault();
    fireAction(btn);
  });

  document.querySelectorAll(".hold-repeat").forEach(bindHoldRepeat);
  document.querySelectorAll(".hold-confirm").forEach(bindHoldConfirm);

  document.addEventListener("keydown", (ev) => {
    if ((ev.key === " " || ev.key === "Enter") && ev.target instanceof HTMLButtonElement && ev.target.dataset.action) {
      ev.preventDefault();
    }
  });

  document.querySelector(".track-actions").addEventListener("click", (ev) => {
    const btn = ev.target.closest("button");
    if (!btn) return;
    if (btn.dataset.mouse) send({ type: "mouse_click", button: btn.dataset.mouse });
    if (btn.dataset.scroll) send({ type: "mouse_scroll", delta: Number(btn.dataset.scroll) });
  });

  els.profileSelect.addEventListener("change", () => {
    send({ type: "set_profile", profileId: els.profileSelect.value });
  });

  els.helpBtn.addEventListener("click", () => els.helpDialog.showModal());
  els.closeHelp.addEventListener("click", () => els.helpDialog.close());

  els.sendText.addEventListener("click", () => {
    const text = els.typeInput.value;
    if (!text) return;
    send({ type: "type", text });
    els.typeInput.value = "";
  });

  bindTrackpad();
  setSurface("play");
}

function bindTrackpad() {
  const el = els.trackpad;
  let last = null;
  let moved = false;
  let pendingX = 0;
  let pendingY = 0;
  let frame = null;

  // One message per screen refresh, however fast the phone reports touches.
  const flush = () => {
    if (frame !== null) cancelAnimationFrame(frame);
    frame = null;
    if (pendingX || pendingY) send({ type: "mouse_move", dx: pendingX, dy: pendingY });
    pendingX = 0;
    pendingY = 0;
  };

  const onDown = (x, y) => {
    last = { x, y };
    moved = false;
  };
  const onMove = (x, y) => {
    if (!last) return;
    const dx = Math.round(x - last.x);
    const dy = Math.round(y - last.y);
    if (Math.abs(dx) > 0 || Math.abs(dy) > 0) {
      moved = true;
      pendingX += dx;
      pendingY += dy;
      if (frame === null) frame = requestAnimationFrame(flush);
      last = { x: last.x + dx, y: last.y + dy };
    }
  };
  const onUp = () => {
    flush();
    if (last && !moved) send({ type: "mouse_click", button: "left" });
    last = null;
  };

  el.addEventListener("pointerdown", (e) => {
    el.setPointerCapture(e.pointerId);
    onDown(e.clientX, e.clientY);
  });
  el.addEventListener("pointermove", (e) => onMove(e.clientX, e.clientY));
  el.addEventListener("pointerup", onUp);
  el.addEventListener("pointercancel", () => { last = null; });
}

async function boot() {
  bindUi();

  // QR deep-link token tries first.
  if (qsToken()) {
    state.token = qsToken();
  }

  try {
    await authenticate();
    els.authGate.classList.add("hidden");
    els.controller.classList.remove("hidden");
    connectWs();
  } catch {
    showPinGate();
  }

  els.pinForm.addEventListener("submit", async (e) => {
    e.preventDefault();
    state.pin = els.pinInput.value.trim();
    sessionStorage.setItem("baycontrol_pin", state.pin);
    try {
      await authenticate();
      els.authError.textContent = "";
      els.authGate.classList.add("hidden");
      els.controller.classList.remove("hidden");
      connectWs();
    } catch (err) {
      els.authError.textContent = err.message || "Auth failed";
    }
  });
}

boot();
