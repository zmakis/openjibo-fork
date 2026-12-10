// OpenJibo TV helper (fork): plays one live TV channel on Jibo's face.
//
// "Hey Jibo, show me Alpha" -> the API calls POST /play here. This service then
//   1. converts the channel with ffmpeg to something Jibo's 2016 Chrome can play
//      (H.264, 540p, ~1.2 Mbit/s, plain http HLS) - one channel at a time, only while watching;
//   2. opens an SSH tunnel to Jibo's face page (Electron remote debugging on 127.0.0.1:9222)
//      and puts a full-screen video player over his face (nothing on the robot is changed;
//      a restart of Jibo undoes everything).
// "Hey Jibo, stop TV" -> POST /stop: the player is removed and ffmpeg stops.
// Tapping Jibo's screen also stops it.
//
// Ports: 8091 = media for Jibo (published on the LAN), 8092 = control (docker network only).

"use strict";
const http = require("http");
const fs = require("fs");
const path = require("path");
const net = require("net");
const { spawn } = require("child_process");

const MEDIA_PORT = +(process.env.TV_MEDIA_PORT || 8091);
const CONTROL_PORT = +(process.env.TV_CONTROL_PORT || 8092);
const JIBO_HOST = (process.env.JIBO_HOST || "").trim();
const JIBO_USER = (process.env.JIBO_SSH_USER || "root").trim();
const PUBLIC_BASE = (process.env.TV_PUBLIC_BASE || "").trim().replace(/\/+$/, "");
const HEIGHT = +(process.env.TV_HEIGHT || 540);
const BITRATE_K = +(process.env.TV_BITRATE_K || 1200);
const DEFAULT_MAX_MIN = +(process.env.TV_MAX_MINUTES || 120);
// Where the OpenJibo API answers on the docker network (taps on the Harmony activity squares go there).
const API_BASE = (process.env.TV_API_BASE || "http://api:8080").trim().replace(/\/+$/, "");
const TUNNEL_PORT = 9223;
// "jibo" = TV sound goes straight to Jibo's media sound channel (aplay over SSH) and the picture plays
// muted in Chrome (his old Chrome's own sound gets stuck after voice commands). "chrome" = Chrome plays it.
const SOUND_MODE = (process.env.TV_SOUND || "jibo").trim().toLowerCase();
const SOUND_DEVICE = (process.env.TV_SOUND_DEVICE || "MediaOut").trim();
// Lip-sync nudge in ms: positive = sound later, negative = sound earlier.
const SOUND_OFFSET_MS = +(process.env.TV_SOUND_OFFSET_MS || 0);
const LIVE_DIR = "/tmp/live";
const HLS_JS = require.resolve("hls.js/dist/hls.min.js");
const KEY_SOURCE = "/ssh/id";
const KEY_COPY = "/tmp/jibo_key";

let ffmpeg = null;
let ffmpegLog = [];
let tunnel = null;
let current = null; // { name, startedAt, stopTimer }
let watchTimer = null;
let gridChannels = [];   // [{ name, url }] for the touch grid
let gridMaxMinutes = 0;
let gridTimer = null;
let soundProcs = null;   // { decoder, ssh } while TV sound plays on Jibo

const log = (...a) => console.log(new Date().toISOString(), ...a);
const sleep = ms => new Promise(r => setTimeout(r, ms));

// ---------- SSH tunnel to Jibo's face page ----------

// ssh wants a private key file only its owner can read, so the read-only mounted key is copied once.
function prepareKey() {
  try {
    if (fs.existsSync(KEY_COPY) && fs.statSync(KEY_COPY).size > 0) return true;
    if (!fs.existsSync(KEY_SOURCE) || fs.statSync(KEY_SOURCE).size === 0) return false;
    const key = fs.readFileSync(KEY_SOURCE);
    try { fs.unlinkSync(KEY_COPY); } catch {}
    fs.writeFileSync(KEY_COPY, key, { mode: 0o600 });
    return true;
  } catch (e) {
    log("SSH key:", e.message);
    return fs.existsSync(KEY_COPY);
  }
}

function portOpen(port) {
  return new Promise(resolve => {
    const s = net.connect(port, "127.0.0.1");
    s.once("connect", () => { s.destroy(); resolve(true); });
    s.once("error", () => resolve(false));
  });
}

async function ensureTunnel() {
  if (tunnel && tunnel.exitCode === null && await portOpen(TUNNEL_PORT)) return;
  if (!JIBO_HOST) throw new Error("JIBO_HOST is not set");
  if (!prepareKey()) throw new Error("no SSH key mounted at /ssh/id (OPENJIBO_TV_SSH_KEY)");
  if (tunnel && tunnel.exitCode === null) tunnel.kill();
  tunnel = spawn("ssh", [
    "-N", "-i", KEY_COPY,
    "-o", "BatchMode=yes",
    "-o", "ExitOnForwardFailure=yes",
    "-o", "StrictHostKeyChecking=accept-new",
    "-o", "UserKnownHostsFile=/tmp/known_hosts",
    // Jibo's old SSH server may only offer older host key types.
    "-o", "HostKeyAlgorithms=+ssh-rsa",
    "-o", "PubkeyAcceptedAlgorithms=+ssh-rsa",
    "-o", "ServerAliveInterval=15",
    "-L", `${TUNNEL_PORT}:127.0.0.1:9222`,
    `${JIBO_USER}@${JIBO_HOST}`
  ], { stdio: ["ignore", "ignore", "pipe"] });
  let err = "";
  tunnel.stderr.on("data", d => { err += d; });
  for (let i = 0; i < 40; i++) {
    if (await portOpen(TUNNEL_PORT)) return;
    if (tunnel.exitCode !== null) throw new Error("SSH to Jibo failed: " + err.trim().slice(-300));
    await sleep(250);
  }
  throw new Error("SSH tunnel to Jibo did not open");
}

// ---------- Chrome DevTools on Jibo's face page ----------

async function facePageSocketUrl() {
  const res = await fetch(`http://127.0.0.1:${TUNNEL_PORT}/json`);
  const pages = await res.json();
  const page = pages.find(p => p.type === "page" && /@be\/be\/index\.html/.test(p.url || "")) ||
               pages.find(p => p.type === "page");
  if (!page) throw new Error("Jibo's face page was not found");
  return page.webSocketDebuggerUrl.replace(/ws:\/\/[^/]+/, `ws://127.0.0.1:${TUNNEL_PORT}`);
}

async function evaluateOnFace(expression) {
  await ensureTunnel();
  const url = await facePageSocketUrl();
  return await new Promise((resolve, reject) => {
    const ws = new WebSocket(url);
    const timer = setTimeout(() => { try { ws.close(); } catch {} reject(new Error("face page timeout")); }, 8000);
    ws.onopen = () => ws.send(JSON.stringify({ id: 1, method: "Runtime.evaluate", params: { expression, returnByValue: true } }));
    ws.onmessage = e => {
      const msg = JSON.parse(e.data);
      if (msg.id !== 1) return;
      clearTimeout(timer);
      ws.close();
      if (msg.result && msg.result.exceptionDetails) reject(new Error(msg.result.exceptionDetails.text));
      else resolve(msg.result && msg.result.result ? msg.result.result.value : undefined);
    };
    ws.onerror = () => { clearTimeout(timer); reject(new Error("face page connection failed")); };
  });
}

// The player put over Jibo's face. Written for Chrome 53 (ES5, no arrow functions).
function playerScript(streamUrl, title) {
  const muted = SOUND_MODE === "jibo" ? "true" : "false";
  return `(function(){
  var old=document.getElementById("jibotv"); if(old){ if(window.__jibotvHls){window.__jibotvHls.destroy();} old.parentNode.removeChild(old); }
  var box=document.createElement("div"); box.id="jibotv";
  box.style.cssText="position:fixed;left:0;top:0;width:1280px;height:720px;z-index:99999;background:#000";
  var v=document.createElement("video"); v.autoplay=true; v.muted=${muted};
  v.style.cssText="width:1280px;height:720px;background:#000";
  var label=document.createElement("div"); label.textContent=${JSON.stringify(title)};
  label.style.cssText="position:absolute;left:0;right:0;top:300px;text-align:center;color:#fff;font:48px sans-serif";
  box.appendChild(v); box.appendChild(label); document.body.appendChild(box);
  v.addEventListener("playing", function(){ label.style.display="none"; });
  var stop=function(){ if(window.__jibotvHls){window.__jibotvHls.destroy(); window.__jibotvHls=null;} if(box.parentNode){box.parentNode.removeChild(box);}
    var x=new XMLHttpRequest(); x.open("POST", ${JSON.stringify(PUBLIC_BASE + "/tap/back")}); x.send(); };
  var stopped=false; var stopOnce=function(e){ if(e){e.stopPropagation();} if(stopped){return;} stopped=true; stop(); };
  box.addEventListener("touchend", stopOnce, true); box.addEventListener("click", stopOnce, true);
  var start=function(){ var h=new Hls({liveSyncDurationCount:3}); window.__jibotvHls=h;
    h.on(Hls.Events.ERROR,function(e,d){ if(d.fatal){ if(d.type==="networkError"){h.startLoad();} else if(d.type==="mediaError"){h.recoverMediaError();} } });
    h.loadSource(${JSON.stringify(streamUrl)}); h.attachMedia(v); };
  if(window.Hls){ start(); } else { var s=document.createElement("script"); s.src=${JSON.stringify(PUBLIC_BASE + "/hls.min.js")}; s.onload=start; document.head.appendChild(s); }
  return "playing";
})()`;
}

// Touch grid of channel squares. Tapping one asks this service (media port) to play it.
// Squares on Jibo's face. Default = the Jibo TV channel grid; opts are used for the Harmony activities.
function gridScript(names, opts) {
  opts = opts || {};
  const title = opts.title || "Jibo TV";
  const prefix = opts.prefix || "/tap/play/";
  const extra = opts.extra || [];
  const highlight = opts.highlight == null ? -1 : opts.highlight;
  return `(function(){
  var old=document.getElementById("jibotvgrid"); if(old){old.parentNode.removeChild(old);}
  var names=${JSON.stringify(names)}; var base=${JSON.stringify(PUBLIC_BASE)};
  var prefix=${JSON.stringify(prefix)}; var extra=${JSON.stringify(extra)}; var hi=${JSON.stringify(highlight)};
  var g=document.createElement("div"); g.id="jibotvgrid";
  g.style.cssText="position:fixed;left:0;top:0;width:1280px;height:720px;z-index:99998;background:#0b1020;overflow-y:auto;-webkit-overflow-scrolling:touch;padding:24px 0 40px 0;box-sizing:border-box;font-family:sans-serif";
  var title=document.createElement("div"); title.textContent=${JSON.stringify(title)};
  title.style.cssText="color:#fff;font-size:40px;margin:0 0 18px 40px;font-weight:bold";
  g.appendChild(title);
  var shownAt=Date.now();
  var send=function(path){ var x=new XMLHttpRequest(); x.open("POST", base+path); x.send(); };
  var tile=function(text, color, path){
    var t=document.createElement("div"); t.textContent=text;
    t.style.cssText="display:inline-block;vertical-align:top;width:280px;height:120px;margin:0 0 20px 32px;border-radius:18px;background:"+color+";color:#fff;font-size:34px;line-height:120px;text-align:center;overflow:hidden;white-space:nowrap;text-overflow:ellipsis";
    // Jibo's face page catches touches for its own gestures, so react to the finger itself
    // (touchend) and also to click (mouse); a finger that moved more than 25px was a scroll.
    var downY=0, done=0;
    var fire=function(){ var now=Date.now(); if(now-done<800||now-shownAt<700){return;} done=now; t.style.background="#4a5a8a"; send(path); };
    t.addEventListener("touchstart",function(e){ downY=e.touches[0].clientY; e.stopPropagation(); }, true);
    t.addEventListener("touchend",function(e){ var y=e.changedTouches[0].clientY; e.stopPropagation(); if(Math.abs(y-downY)<=25){ e.preventDefault(); fire(); } }, true);
    t.addEventListener("mousedown",function(e){ e.stopPropagation(); }, true);
    t.addEventListener("click",function(e){ e.stopPropagation(); fire(); }, true);
    g.appendChild(t); };
  tile("\u2715 Close", "#7a2a2a", "/tap/close");
  for(var i=0;i<names.length;i++){ tile(names[i], i===hi ? "#1f7a4d" : "#24345e", prefix+i); }
  for(var j=0;j<extra.length;j++){ tile(extra[j].text, extra[j].color, extra[j].path); }
  document.body.appendChild(g);
  return "grid";
})()`;
}

const REMOVE_GRID_SCRIPT = `(function(){var g=document.getElementById("jibotvgrid");if(g&&g.parentNode){g.parentNode.removeChild(g);return "removed";}return "none";})()`;

async function showGrid() {
  if (!PUBLIC_BASE) throw new Error("TV_PUBLIC_BASE is not set");
  if (gridChannels.length === 0) throw new Error("no channels");
  await evaluateOnFace(gridScript(gridChannels.map(c => c.name)));
  if (gridTimer) clearTimeout(gridTimer);
  // Close an untouched grid after 2 minutes.
  gridTimer = setTimeout(() => { if (!current) hideGrid().catch(() => {}); }, 120000);
}

// Harmony activities sent by the API ("what can I watch?"): names, tap token, current one.
let activityGrid = null;

async function showActivityGrid() {
  if (!PUBLIC_BASE) throw new Error("TV_PUBLIC_BASE is not set");
  await evaluateOnFace(gridScript(activityGrid.items, {
    title: activityGrid.title, prefix: "/tap/act/", highlight: activityGrid.current,
    extra: [{ text: "\u23FB Power off", color: "#5a3a1a", path: "/tap/act/off" }]
  }));
  if (gridTimer) clearTimeout(gridTimer);
  gridTimer = setTimeout(() => { if (!current) hideGrid().catch(() => {}); }, 120000);
}

// A tap on an activity square: the API checks the token and starts the activity in Home Assistant.
function sendActivityTap(pick) {
  return new Promise(resolve => {
    const body = JSON.stringify({ token: activityGrid ? activityGrid.token : "", pick: String(pick) });
    const target = new URL(API_BASE + "/harmony/tap");
    const req = http.request({ hostname: target.hostname, port: target.port || 80, path: target.pathname, method: "POST",
      headers: { "Content-Type": "application/json", "Content-Length": Buffer.byteLength(body) }, timeout: 8000 }, res => {
      res.resume(); log(`activity tap ${pick} -> ${res.statusCode}`); resolve(res.statusCode === 200);
    });
    req.on("error", e => { log("activity tap failed:", e.message); resolve(false); });
    req.on("timeout", () => req.destroy());
    req.end(body);
  });
}

async function hideGrid() {
  if (gridTimer) { clearTimeout(gridTimer); gridTimer = null; }
  await evaluateOnFace(REMOVE_GRID_SCRIPT);
}

const REMOVE_SCRIPT = `(function(){var b=document.getElementById("jibotv");if(window.__jibotvHls){window.__jibotvHls.destroy();window.__jibotvHls=null;}if(b&&b.parentNode){b.parentNode.removeChild(b);return "removed";}return "none";})()`;
const PRESENT_SCRIPT = `!!document.getElementById("jibotv")`;
// Keep-alive: old Chrome (Jibo's Electron 1.4) switches to a silent fake sound output for good if
// opening the sound fails once (e.g. while Jibo is talking or listening). A silent sound that plays
// all the time keeps the page's sound channel open, so TV players join it instead of re-opening it.
const SILENT_WAV = "data:audio/wav;base64,UklGRmQfAABXQVZFZm10IBAAAAABAAEAQB8AAIA+AAACABAAZGF0YUAfAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==";
const KEEPALIVE_SCRIPT = `(function(){var a=window.__jibotvKeep;if(!a||!document.body.contains(a)){a=document.createElement("audio");a.id="jibotvkeep";a.src=${JSON.stringify(SILENT_WAV)};a.loop=true;a.style.display="none";document.body.appendChild(a);window.__jibotvKeep=a;}if(a.paused){a.play();}return {paused:a.paused,audioBytes:a.webkitAudioDecodedByteCount};})()`;

// What the player on Jibo's face is doing (shown by GET /status).
const PLAYER_STATE_SCRIPT = `(function(){var v=document.querySelector("#jibotv video");if(!v)return null;return {muted:v.muted,volume:v.volume,paused:v.paused,time:Math.round(v.currentTime),audioBytes:v.webkitAudioDecodedByteCount,videoBytes:v.webkitVideoDecodedByteCount,dropped:v.webkitDroppedFrameCount,decoded:v.webkitDecodedFrameCount};})()`;

// ---------- ffmpeg ----------

function startFfmpeg(sourceUrl) {
  fs.rmSync(LIVE_DIR, { recursive: true, force: true });
  fs.mkdirSync(LIVE_DIR, { recursive: true });
  ffmpegLog = [];
  const args = [
    "-hide_banner", "-loglevel", "warning",
    "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5",
    "-i", sourceUrl,
    "-map", "0:v:0", "-map", "0:a:0?",
    "-vf", `scale=-2:${HEIGHT}`, "-r", "25",
    "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency", "-profile:v", "main",
    "-b:v", `${BITRATE_K}k`, "-maxrate", `${Math.round(BITRATE_K * 1.2)}k`, "-bufsize", `${BITRATE_K * 2}k`,
    "-g", "50", "-keyint_min", "50", "-sc_threshold", "0",
    "-c:a", "aac", "-b:a", "96k", "-ac", "2",
    "-f", "hls", "-hls_time", "2", "-hls_list_size", "6", "-hls_flags", "delete_segments",
    path.join(LIVE_DIR, "index.m3u8")
  ];
  const proc = spawn("ffmpeg", args, { stdio: ["ignore", "ignore", "pipe"] });
  proc.stderr.on("data", d => {
    ffmpegLog.push(...String(d).split("\n").filter(Boolean));
    ffmpegLog = ffmpegLog.slice(-20);
  });
  proc.on("exit", code => {
    log(`ffmpeg exited (${code})`, ffmpegLog.slice(-3).join(" | "));
    if (ffmpeg === proc) { ffmpeg = null; stop("converter stopped").catch(() => {}); }
  });
  return proc;
}

async function waitForSegments(min, timeoutMs) {
  const playlist = path.join(LIVE_DIR, "index.m3u8");
  const until = Date.now() + timeoutMs;
  while (Date.now() < until) {
    if (!ffmpeg) throw new Error("the converter could not read the channel: " + ffmpegLog.slice(-2).join(" | "));
    if (fs.existsSync(playlist)) {
      const count = (fs.readFileSync(playlist, "utf8").match(/\.ts/g) || []).length;
      if (count >= min) return;
    }
    await sleep(500);
  }
  throw new Error("the channel took too long to start");
}

// ---------- TV sound straight to Jibo's speaker ----------

function sshArgs(remoteCommand) {
  return ["-T", "-i", KEY_COPY, "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new",
    "-o", "UserKnownHostsFile=/tmp/known_hosts", "-o", "HostKeyAlgorithms=+ssh-rsa",
    "-o", "PubkeyAcceptedAlgorithms=+ssh-rsa", `${JIBO_USER}@${JIBO_HOST}`, remoteCommand];
}

// Reads the same converted stream the picture uses (same live position: 3 pieces from the end,
// like the player) and plays it on Jibo as raw 48 kHz mono, which his sound mixer uses natively.
function startSound() {
  stopSound();
  if (!prepareKey()) { log("sound: no SSH key"); return; }
  const filters = [];
  if (SOUND_OFFSET_MS > 0) filters.push(`adelay=${SOUND_OFFSET_MS}`);
  if (SOUND_OFFSET_MS < 0) filters.push(`atrim=start=${-SOUND_OFFSET_MS / 1000}`, "asetpts=PTS-STARTPTS");
  const decoder = spawn("ffmpeg", [
    "-hide_banner", "-loglevel", "error", "-re",
    "-live_start_index", "-3", "-i", `http://127.0.0.1:${MEDIA_PORT}/live/index.m3u8`,
    "-vn", ...(filters.length ? ["-af", filters.join(",")] : []),
    "-ac", "1", "-ar", "48000", "-f", "s16le", "-"
  ], { stdio: ["ignore", "pipe", "pipe"] });
  const player = spawn("ssh", sshArgs(`aplay -q -D ${SOUND_DEVICE} -t raw -f S16_LE -r 48000 -c 1 --buffer-time=300000`),
    { stdio: ["pipe", "ignore", "pipe"] });
  decoder.stdout.pipe(player.stdin);
  player.stdin.on("error", () => {});
  let err = "";
  decoder.stderr.on("data", d => { err = (err + d).slice(-300); });
  player.stderr.on("data", d => { err = (err + d).slice(-300); });
  const procs = { decoder, player };
  const ended = who => () => {
    if (soundProcs === procs) {
      log(`sound: ${who} ended`, err.trim());
      stopSound();
      // Keep the sound going while the TV is still on (e.g. a hiccup in the stream).
      if (current) setTimeout(() => { if (current && !soundProcs) startSound(); }, 2000);
    }
  };
  decoder.on("exit", ended("decoder"));
  player.on("exit", ended("aplay"));
  soundProcs = procs;
  log(`sound: playing on Jibo (${SOUND_DEVICE}, offset ${SOUND_OFFSET_MS} ms)`);
}

function stopSound() {
  const procs = soundProcs;
  soundProcs = null;
  if (!procs) return;
  try { procs.decoder.kill("SIGTERM"); } catch {}
  try { procs.player.stdin.end(); procs.player.kill("SIGTERM"); } catch {}
}

// Waits until the picture is actually moving on Jibo, so the sound starts with it.
async function waitForPicture(timeoutMs) {
  const until = Date.now() + timeoutMs;
  while (Date.now() < until) {
    try {
      const state = await evaluateOnFace(PLAYER_STATE_SCRIPT);
      if (state && state.decoded > 0 && !state.paused) return true;
    } catch {}
    await sleep(500);
  }
  return false;
}

// TV volume = Jibo's "Media Out" sound knob (card 2), so his own voice keeps its loudness.
function setVolume(change) {
  return new Promise((resolve, reject) => {
    if (!prepareKey()) return reject(new Error("no SSH key"));
    const arg = /^\d{1,3}%[+-]?$/.test(change) ? change : null;
    if (!arg) return reject(new Error("bad volume"));
    const proc = spawn("ssh", sshArgs(`amixer -c 2 sset 'Media Out' ${arg} | grep -o '\\[[0-9]*%\\]' | head -1`),
      { stdio: ["ignore", "pipe", "pipe"] });
    let out = "";
    proc.stdout.on("data", d => { out += d; });
    proc.on("exit", code => code === 0 ? resolve(out.replace(/[\[\]\s]/g, "")) : reject(new Error("amixer failed")));
  });
}

// ---------- robot status (settings page) ----------

// One SSH call reads Jibo's own Linux files: uptime, load, memory, every temperature sensor,
// every battery/charger entry, disk use and the TV volume knob. Read only; nothing is changed.
const ROBOT_PROBE = String.raw`echo "@up $(cat /proc/uptime)"; echo "@load $(cat /proc/loadavg)";
grep -E '^(MemTotal|MemAvailable|MemFree|Buffers|Cached):' /proc/meminfo | sed 's/^/@mem /';
for z in /sys/class/thermal/thermal_zone*; do [ -r $z/temp ] && echo "@temp $(cat $z/type 2>/dev/null | tr ' ' _) $(cat $z/temp 2>/dev/null)"; done;
for h in /sys/class/hwmon/hwmon*; do n=$(cat $h/name 2>/dev/null | tr ' ' _); for t in $h/temp*_input; do [ -r $t ] && echo "@temp $n $(cat $t)"; done; done;
for p in /sys/class/power_supply/*; do [ -r $p/uevent ] && sed "s|^|@ps $(basename $p) |" $p/uevent; done;
df -k / /var 2>/dev/null | sed 's/^/@df /';
echo "@ncpu $(grep -c ^processor /proc/cpuinfo)"; echo "@kernel $(uname -r)"; echo "@procs $(ls -d /proc/[0-9]* 2>/dev/null | wc -l)";
for f in /sys/devices/system/cpu/cpu[0-9]*/cpufreq/scaling_cur_freq; do [ -r $f ] && echo "@freq $(cat $f)"; done;
for h in /sys/class/hwmon/hwmon*; do for f in $h/fan*_input; do [ -r $f ] && echo "@fan $(cat $h/name 2>/dev/null | tr ' ' _) $(cat $f)"; done; done;
grep -E '^ *wlan[0-9]:' /proc/net/wireless 2>/dev/null | sed 's/^/@wifi /';
echo "@ip $(ip -4 -o addr show wlan0 2>/dev/null | awk '{print $4}' | head -1)";
echo "@vol $(amixer -c 2 sget 'Media Out' 2>/dev/null | grep -o '\[[0-9]*%\]' | head -1)"`;

let robotCache = null; // { at, data }

function parseRobot(text) {
  const data = { online: true, temps: [], power: [], disks: [], checkedAt: new Date().toISOString() };
  const ps = {};
  const celsius = v => { const n = +v; if (!isFinite(n)) return null; return Math.round((Math.abs(n) > 1000 ? n / 1000 : n) * 10) / 10; };
  for (const line of text.split("\n")) {
    const [tag, ...rest] = line.trim().split(/\s+/);
    if (tag === "@up") data.uptimeSec = Math.round(+rest[0]) || null;
    else if (tag === "@load") data.load = rest.slice(0, 3).map(Number);
    else if (tag === "@mem") {
      const kb = +rest[1];
      if (rest[0] === "MemTotal:") data.memTotalMb = Math.round(kb / 1024);
      if (rest[0] === "MemAvailable:") data.memFreeMb = Math.round(kb / 1024);
      // Old kernels (Jibo runs 3.10) have no MemAvailable: free + buffers + cache is the usable memory.
      if (rest[0] === "MemFree:" || rest[0] === "Buffers:" || rest[0] === "Cached:") data._memLooseKb = (data._memLooseKb || 0) + kb;
    } else if (tag === "@temp" && rest.length >= 2) {
      const c = celsius(rest[1]);
      if (c != null && c > -40 && c < 150) data.temps.push({ name: rest[0] || "sensor", c });
    } else if (tag === "@ps" && rest.length >= 2) {
      const eq = rest[1].indexOf("=");
      if (eq > 0) (ps[rest[0]] = ps[rest[0]] || {})[rest[1].slice(0, eq).replace(/^POWER_SUPPLY_/, "")] = rest.slice(1).join(" ").slice(eq + 1);
    } else if (tag === "@df" && rest.length >= 5 && /%$/.test(rest[3])) {
      if (!data.disks.some(d => d.mount === rest[4])) data.disks.push({ mount: rest[4], usedPct: parseInt(rest[3], 10) });
    } else if (tag === "@ncpu") data.cores = +rest[0] || null;
    else if (tag === "@kernel") data.kernel = rest[0] || null;
    else if (tag === "@procs") data.processes = +rest[0] || null;
    else if (tag === "@freq") (data.cpuMhz = data.cpuMhz || []).push(Math.round(+rest[0] / 1000));
    else if (tag === "@fan" && rest.length >= 2) (data.fans = data.fans || []).push({ name: rest[0], rpm: +rest[1] });
    else if (tag === "@wifi" && rest.length >= 4) {
      // /proc/net/wireless: "wlan0: status link level noise ..."
      data.wifi = { iface: rest[0].replace(":", ""), link: parseFloat(rest[2]), level: parseFloat(rest[3]) };
    } else if (tag === "@ip") data.ip = (rest[0] || "").split("/")[0] || null;
    else if (tag === "@vol") data.tvVolume = (rest[0] || "").replace(/[\[\]]/g, "") || null;
  }
  if (data.memFreeMb == null && data._memLooseKb) data.memFreeMb = Math.round(data._memLooseKb / 1024);
  delete data._memLooseKb;
  // The same sensor shows up as a thermal zone and as a hwmon entry: keep one per name (the warmest).
  // Unnamed sensors that repeat (e.g. six "iio_hwmon") become one row with their range.
  const byName = new Map();
  for (const t of data.temps) {
    const key = t.name.toLowerCase();
    (byName.get(key) || byName.set(key, []).get(key)).push(t);
  }
  data.temps = [];
  for (const group of byName.values()) {
    const max = Math.max(...group.map(t => t.c)), min = Math.min(...group.map(t => t.c));
    const distinct = new Set(group.map(t => t.c)).size;
    if (group.length > 2 && distinct > 1) data.temps.push({ name: group[0].name, c: max, min, count: group.length });
    else data.temps.push({ name: group[0].name, c: max });
  }
  for (const [name, p] of Object.entries(ps)) {
    const num = (k, div) => p[k] != null && isFinite(+p[k]) ? Math.round(+p[k] / div * 100) / 100 : null;
    data.power.push({
      name, type: p.TYPE || null, status: p.STATUS || null, health: p.HEALTH || null,
      online: p.ONLINE != null ? p.ONLINE === "1" : null,
      capacity: num("CAPACITY", 1), voltage: num("VOLTAGE_NOW", 1e6), current: num("CURRENT_NOW", 1e6),
      temp: num("TEMP", 10), cycles: num("CYCLE_COUNT", 1)
    });
  }
  return data;
}

function readRobot() {
  if (robotCache && Date.now() - robotCache.at < 10000) return Promise.resolve(robotCache.data);
  return new Promise(resolve => {
    if (!JIBO_HOST || !prepareKey()) return resolve({ online: false, error: "Jibo's address or SSH key is not set" });
    const proc = spawn("ssh", ["-o", "ConnectTimeout=5", ...sshArgs(ROBOT_PROBE.replace(/\n/g, " "))],
      { stdio: ["ignore", "pipe", "pipe"] });
    let out = "", err = "";
    const timer = setTimeout(() => proc.kill("SIGKILL"), 12000);
    proc.stdout.on("data", d => { out += d; });
    proc.stderr.on("data", d => { err = (err + d).slice(-300); });
    proc.on("exit", () => {
      clearTimeout(timer);
      const data = out.includes("@up") ? parseRobot(out)
        : { online: false, error: "Jibo did not answer (" + (err.trim().split("\n").pop() || "no reply") + ")" };
      if (data.online) data.tvPlaying = current ? current.name : null;
      robotCache = { at: Date.now(), data };
      resolve(data);
    });
  });
}

// ---------- play / stop ----------

async function play(name, sourceUrl, maxMinutes) {
  if (!PUBLIC_BASE) throw new Error("TV_PUBLIC_BASE is not set");
  await stop("switching channel");
  log(`play: ${name}`);
  ffmpeg = startFfmpeg(sourceUrl);
  current = { name, startedAt: new Date().toISOString(), stopTimer: null };
  const startedAs = current;
  try {
    await waitForSegments(3, 30000);
    await evaluateOnFace(playerScript(`${PUBLIC_BASE}/live/index.m3u8?t=${Date.now()}`, name));
    await hideGrid().catch(() => {});
    if (SOUND_MODE === "jibo") {
      await waitForPicture(20000);
      if (current === startedAs) startSound();
    }
  } catch (e) {
    log("play failed:", e.message);
    if (current === startedAs) await stop("start failed");
    throw e;
  }
  if (current !== startedAs) return;   // another channel was picked meanwhile
  const minutes = maxMinutes > 0 ? maxMinutes : DEFAULT_MAX_MIN;
  current.stopTimer = setTimeout(() => stop("time limit").catch(() => {}), minutes * 60000);
  // If the player disappears (screen tapped, Jibo restarted), stop converting.
  // Each check belongs to this channel only: a check still running from an earlier channel
  // must not stop the next one.
  const session = current;
  watchTimer = setInterval(async () => {
    try {
      const present = await evaluateOnFace(PRESENT_SCRIPT);
      if (!present && current === session) await stop("player closed on Jibo");
    } catch { /* Jibo busy or rebooting: check again next time */ }
  }, 20000);
}

async function stop(reason) {
  if (watchTimer) { clearInterval(watchTimer); watchTimer = null; }
  if (current && current.stopTimer) clearTimeout(current.stopTimer);
  const was = current;
  current = null;
  stopSound();
  const proc = ffmpeg;
  ffmpeg = null;
  if (proc && proc.exitCode === null) proc.kill("SIGTERM");
  if (was) {
    log(`stop: ${was.name} (${reason})`);
    try { await evaluateOnFace(REMOVE_SCRIPT); } catch (e) { log("remove player:", e.message); }
  }
}

// ---------- HTTP ----------

function send(res, code, body, type) {
  res.writeHead(code, { "Content-Type": type || "application/json", "Cache-Control": "no-cache", "Access-Control-Allow-Origin": "*" });
  res.end(typeof body === "string" || Buffer.isBuffer(body) ? body : JSON.stringify(body));
}

// Media for Jibo: the converted stream and the player library.
http.createServer((req, res) => {
  const url = new URL(req.url, "http://x");
  // Taps from the grid / player on Jibo's face. Only channels already sent by the API can be played.
  if (req.method === "POST" && url.pathname.startsWith("/tap/")) {
    const tap = url.pathname.slice(5);
    send(res, 202, { ok: true });
    (async () => {
      const pick = tap.match(/^play\/(\d+)$/);
      if (pick && gridChannels[+pick[1]]) {
        if (gridTimer) { clearTimeout(gridTimer); gridTimer = null; }
        const c = gridChannels[+pick[1]];
        await play(c.name, c.url, gridMaxMinutes);
      } else if (/^act\/(\d+|off)$/.test(tap) && activityGrid) {
        if (gridTimer) { clearTimeout(gridTimer); gridTimer = null; }
        await hideGrid();
        await sendActivityTap(tap.slice(4));
        activityGrid = null;
      } else if (tap === "back") {
        await stop("tapped");
        if (gridChannels.length) await showGrid();
      } else if (tap === "close") {
        if (activityGrid) { activityGrid = null; await hideGrid(); return; }
        await stop("closed");
        await hideGrid();
      }
    })().catch(e => log("tap failed:", e.message));
    return;
  }
  if (url.pathname === "/hls.min.js") return send(res, 200, fs.readFileSync(HLS_JS), "application/javascript");
  const m = url.pathname.match(/^\/live\/([\w.-]+)$/);
  if (m) {
    const file = path.join(LIVE_DIR, m[1]);
    if (!fs.existsSync(file)) return send(res, 404, "not found", "text/plain");
    const type = file.endsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t";
    return send(res, 200, fs.readFileSync(file), type);
  }
  send(res, 404, "not found", "text/plain");
}).listen(MEDIA_PORT, () => log(`media on :${MEDIA_PORT}`));

// Control for the OpenJibo API (not published outside the docker network).
http.createServer((req, res) => {
  const url = new URL(req.url, "http://x");
  let body = "";
  req.on("data", d => { body += d; if (body.length > 10000) req.destroy(); });
  req.on("end", async () => {
    try {
      if (req.method === "POST" && url.pathname === "/play") {
        const { name, url: source, maxMinutes } = JSON.parse(body || "{}");
        if (!source || !/^https?:\/\//i.test(source)) return send(res, 400, { error: "url required" });
        // Answer at once: starting takes ~10 s and Jibo speaks meanwhile.
        send(res, 202, { status: "starting", name });
        play(String(name || "TV"), source, +maxMinutes || 0).catch(() => {});
        return;
      }
      if (req.method === "POST" && url.pathname === "/grid") {
        const { channels, maxMinutes } = JSON.parse(body || "{}");
        gridChannels = (Array.isArray(channels) ? channels : [])
          .filter(c => c && c.name && /^https?:\/\//i.test(c.url || ""))
          .map(c => ({ name: String(c.name).slice(0, 40), url: c.url }));
        gridMaxMinutes = +maxMinutes || 0;
        activityGrid = null;
        await stop("opening the channel grid");
        await showGrid();
        return send(res, 200, { status: "grid", channels: gridChannels.length });
      }
      if (req.method === "POST" && url.pathname === "/activities") {
        const { title, items, current: cur, token } = JSON.parse(body || "{}");
        const names = (Array.isArray(items) ? items : []).map(x => String(x).slice(0, 40)).filter(Boolean).slice(0, 24);
        if (!names.length || !token) return send(res, 400, { error: "items and token required" });
        await stop("opening the activity list");
        activityGrid = { title: String(title || "Family Room").slice(0, 40), items: names, current: Number.isInteger(cur) ? cur : -1, token: String(token) };
        await showActivityGrid();
        return send(res, 200, { status: "activities", items: names.length });
      }
      if (req.method === "POST" && url.pathname === "/volume") {
        const { change } = JSON.parse(body || "{}");
        const level = await setVolume(String(change || ""));
        log(`volume: ${change} -> ${level}`);
        return send(res, 200, { volume: level });
      }
      if (req.method === "POST" && url.pathname === "/stop") {
        await stop("asked to stop");
        await hideGrid().catch(() => {});
        return send(res, 200, { status: "stopped" });
      }
      // Instant answer for the API ("is TV on?"), without asking Jibo anything.
      if (url.pathname === "/playing")
        return send(res, 200, { playing: current ? current.name : null });
      if (url.pathname === "/robot") return send(res, 200, await readRobot());
      if (url.pathname === "/status") {
        let player = null;
        try { player = current ? await evaluateOnFace(PLAYER_STATE_SCRIPT) : null; } catch (e) { player = { error: e.message }; }
        const keepAlive = null;
        return send(res, 200, { playing: current ? current.name : null, since: current ? current.startedAt : null, player, keepAlive, converterLog: ffmpegLog.slice(-5) });
      }
      send(res, 404, { error: "not found" });
    } catch (e) {
      send(res, 500, { error: e.message });
    }
  });
}).listen(CONTROL_PORT, () => log(`control on :${CONTROL_PORT}, Jibo=${JIBO_HOST || "(not set)"}, public=${PUBLIC_BASE || "(not set)"}`));

// Start the keep-alive as soon as Jibo is reachable, and put it back after he restarts.
async function keepSoundAlive() {
  if (!JIBO_HOST || !PUBLIC_BASE) return;
  try {
    const state = await evaluateOnFace(KEEPALIVE_SCRIPT);
    if (state && state.audioBytes === 0 && !state.paused && !keepSoundAlive.warned) {
      keepSoundAlive.warned = true;
      log("keep-alive: no sound decoded - Jibo's Chrome sound is stuck; restart Jibo once to clear it");
    }
    if (state && state.audioBytes > 0) keepSoundAlive.warned = false;
  } catch { /* Jibo off or booting: try again later */ }
}
// Off by default: a sound that always plays stopped Jibo noticing when people finish talking.
if (process.env.TV_KEEPALIVE === "true") {
  setTimeout(keepSoundAlive, 3000);
  setInterval(keepSoundAlive, 30000);
}

process.on("SIGTERM", async () => { await stop("shutting down"); if (tunnel) tunnel.kill(); process.exit(0); });
