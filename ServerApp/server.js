#!/usr/bin/env node
'use strict';

/*
 * PST 终端安全运营中心 - 服务端
 *
 * 零外部依赖：Node 22+ 内置 http + node:sqlite。
 * 接收客户端 POST 的 port-security-tool.device-report 报文，
 * 落库后为数据大屏提供汇总、主机列表、主机详情和历史接口。
 */

const http = require('node:http');
const dgram = require('node:dgram');
const net = require('node:net');
const os = require('node:os');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { DatabaseSync } = require('node:sqlite');

// pkg 打包后 __dirname 在只读快照里；配置、数据库必须放到 exe 同级。
const APP_ROOT = process.pkg ? path.dirname(process.execPath) : __dirname;
const PUBLIC_DIR = path.join(__dirname, 'public');
const CONFIG_PATH = process.env.PST_CONFIG || path.join(APP_ROOT, 'config.json');

const DEFAULT_CONFIG = {
  port: 8080,
  host: '0.0.0.0',
  publicBaseUrl: '',
  dashboardToken: '',
  dbFile: 'data/pst.db',
  staleMinutes: 10,
  discoveryPort: 18762,
  agentToken: '',
  pollEnabled: false,
  pollIntervalMinutes: 15,
};

// 单 exe 首次运行：在 exe 同级生成可编辑的 config.json
if (!fs.existsSync(CONFIG_PATH)) {
  try {
    fs.writeFileSync(CONFIG_PATH, JSON.stringify(DEFAULT_CONFIG, null, 2) + '\n', 'utf8');
    console.log('[config] 已生成 ' + CONFIG_PATH + '，请在「系统设置」里配置拉取令牌后重启');
  } catch (err) {
    console.error('[config] 无法生成配置文件：' + err.message);
  }
}

let fileConfig = {};
try {
  fileConfig = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8'));
} catch (err) {
  if (fs.existsSync(CONFIG_PATH)) {
    console.error('[config] 读取失败：' + err.message);
  }
}

const config = {
  port: Number(process.env.PST_PORT || fileConfig.port || 8080),
  host: process.env.PST_HOST || fileConfig.host || '0.0.0.0',
  publicBaseUrl: String(process.env.PST_PUBLIC_URL ?? fileConfig.publicBaseUrl ?? '').replace(/\/+$/, ''),
  dashboardToken: process.env.PST_DASH_TOKEN ?? fileConfig.dashboardToken ?? '',
  dbFile: process.env.PST_DB || fileConfig.dbFile || 'data/pst.db',
  staleMinutes: Math.max(2, Number(process.env.PST_STALE_MINUTES || fileConfig.staleMinutes || 10)),
  discoveryPort: Number(process.env.PST_DISCOVERY_PORT || fileConfig.discoveryPort || 18762),
  agentToken: process.env.PST_AGENT_TOKEN ?? fileConfig.agentToken ?? '',
  pollEnabled: String(process.env.PST_POLL_ENABLED ?? fileConfig.pollEnabled ?? false) === 'true'
    || process.env.PST_POLL_ENABLED === '1' || fileConfig.pollEnabled === true,
  pollIntervalMinutes: Math.max(1, Number(process.env.PST_POLL_MINUTES || fileConfig.pollIntervalMinutes || 15)),
};
if (!Number.isInteger(config.discoveryPort) || config.discoveryPort < 1024 || config.discoveryPort > 65535) {
  config.discoveryPort = 18762;
}
if (!Number.isFinite(config.pollIntervalMinutes) || config.pollIntervalMinutes < 1) config.pollIntervalMinutes = 15;

const DB_PATH = path.isAbsolute(config.dbFile) ? config.dbFile : path.join(APP_ROOT, config.dbFile);
fs.mkdirSync(path.dirname(DB_PATH), { recursive: true });

const db = new DatabaseSync(DB_PATH);
db.exec(`
  PRAGMA journal_mode = WAL;
  PRAGMA synchronous = NORMAL;

  CREATE TABLE IF NOT EXISTS devices (
    device_id       TEXT PRIMARY KEY,
    computer_name   TEXT NOT NULL,
    domain          TEXT,
    current_user    TEXT,
    serial_number   TEXT,
    os_caption      TEXT,
    os_version      TEXT,
    cpu_model       TEXT,
    memory_gb       REAL,
    primary_ip      TEXT,
    primary_mac     TEXT,
    agent_version   TEXT,
    first_seen      INTEGER NOT NULL,
    last_seen       INTEGER NOT NULL,
    last_report_id  TEXT,
    report_count    INTEGER NOT NULL DEFAULT 0,
    risk_score      INTEGER NOT NULL DEFAULT 0,
    risk_level      TEXT NOT NULL DEFAULT 'low',
    ports_total     INTEGER NOT NULL DEFAULT 0,
    ports_blocked   INTEGER NOT NULL DEFAULT 0,
    ports_exposed   INTEGER NOT NULL DEFAULT 0,
    critical_count  INTEGER NOT NULL DEFAULT 0
  );

  CREATE TABLE IF NOT EXISTS reports (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    report_id       TEXT NOT NULL UNIQUE,
    device_id       TEXT NOT NULL,
    computer_name   TEXT,
    collected_at    TEXT,
    collected_ts    INTEGER NOT NULL,
    received_at     INTEGER NOT NULL,
    client_ip       TEXT,
    risk_score      INTEGER NOT NULL DEFAULT 0,
    risk_level      TEXT NOT NULL DEFAULT 'low',
    ports_total     INTEGER NOT NULL DEFAULT 0,
    ports_blocked   INTEGER NOT NULL DEFAULT 0,
    ports_exposed   INTEGER NOT NULL DEFAULT 0,
    critical_count  INTEGER NOT NULL DEFAULT 0,
    payload         TEXT NOT NULL
  );

  CREATE INDEX IF NOT EXISTS idx_reports_device
    ON reports(device_id, collected_ts DESC);
  CREATE INDEX IF NOT EXISTS idx_reports_collected
    ON reports(collected_ts DESC);
  CREATE INDEX IF NOT EXISTS idx_devices_last_seen
    ON devices(last_seen DESC);

  CREATE TABLE IF NOT EXISTS agents (
    ip              TEXT PRIMARY KEY,
    port            INTEGER NOT NULL,
    device_id       TEXT,
    computer_name   TEXT,
    user_name       TEXT,
    agent_version   TEXT,
    token_required  INTEGER NOT NULL DEFAULT 0,
    first_seen      INTEGER NOT NULL,
    last_seen       INTEGER NOT NULL,
    last_poll_at    INTEGER,
    last_poll_ok    INTEGER,
    last_poll_msg   TEXT
  );
`);

// ---------------- 小工具 ----------------

function sendJson(res, status, obj) {
  const body = JSON.stringify(obj);
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'Content-Length': Buffer.byteLength(body),
    'Access-Control-Allow-Origin': '*',
  });
  res.end(body);
}

function readBody(req, limit = 16 * 1024 * 1024) {
  return new Promise((resolve, reject) => {
    let size = 0;
    const chunks = [];
    req.on('data', (chunk) => {
      size += chunk.length;
      if (size > limit) {
        reject(new Error('请求体超过限制'));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    req.on('error', reject);
  });
}

function asText(v) {
  return v == null ? '' : String(v).trim();
}

function asInt(v, fallback = 0) {
  const n = Number(v);
  return Number.isFinite(n) ? Math.trunc(n) : fallback;
}

function asNum(v, fallback = 0) {
  const n = Number(v);
  return Number.isFinite(n) ? n : fallback;
}

function decodeHeader(v) {
  const s = asText(v);
  if (!s) return '';
  try { return decodeURIComponent(s); } catch { return s; }
}

function clientIp(req) {
  const raw = asText(req.headers['x-forwarded-for']).split(',')[0].trim()
    || req.socket.remoteAddress
    || '';
  return raw.replace(/^::ffff:/, '');
}

function bearer(req) {
  const h = asText(req.headers.authorization);
  return h.startsWith('Bearer ') ? h.slice(7).trim() : '';
}

function dashboardAllowed(req, url) {
  if (!config.dashboardToken) return true;
  const token = asText(req.headers['x-dashboard-token']) || asText(url.searchParams.get('token'));
  return token === config.dashboardToken;
}

function requestHostname(req) {
  const host = asText(req.headers.host);
  try {
    return new URL('http://' + (host || 'localhost')).hostname;
  } catch {
    return host.split(':')[0] || 'localhost';
  }
}

function baseUrlFor(req) {
  if (config.publicBaseUrl) return config.publicBaseUrl;
  const proto = asText(req.headers['x-forwarded-proto']).split(',')[0].trim() || 'http';
  const host = config.host === '0.0.0.0' ? requestHostname(req) : config.host;
  return proto + '://' + host + ':' + config.port;
}

function settingsPayload(req) {
  const base = baseUrlFor(req).replace(/\/+$/, '');
  return {
    host: config.host,
    port: config.port,
    publicBaseUrl: config.publicBaseUrl,
    staleMinutes: config.staleMinutes,
    dashboardTokenSet: !!config.dashboardToken,
    discoveryPort: config.discoveryPort,
    agentTokenSet: !!config.agentToken,
    pollEnabled: config.pollEnabled,
    pollIntervalMinutes: config.pollIntervalMinutes,
    dashboardUrl: base + '/',
    configPath: CONFIG_PATH,
    dbFile: config.dbFile,
  };
}

function persistConfig() {
  let current = {};
  try { current = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8')); } catch { }
  const next = Object.assign({}, current, {
    port: config.port,
    host: config.host,
    publicBaseUrl: config.publicBaseUrl,
    dashboardToken: config.dashboardToken,
    dbFile: config.dbFile,
    staleMinutes: config.staleMinutes,
    discoveryPort: config.discoveryPort,
    agentToken: config.agentToken,
    pollEnabled: config.pollEnabled,
    pollIntervalMinutes: config.pollIntervalMinutes,
  });
  delete next.ingestPath;
  delete next.ingestToken;
  const tmp = CONFIG_PATH + '.tmp-' + process.pid;
  fs.writeFileSync(tmp, JSON.stringify(next, null, 2) + '\n', 'utf8');
  try {
    fs.renameSync(tmp, CONFIG_PATH);
  } catch {
    fs.copyFileSync(tmp, CONFIG_PATH);
    try { fs.unlinkSync(tmp); } catch { }
  }
}

const RESERVED_PATHS = new Set([
  '/', '/api/health', '/api/config', '/api/settings', '/api/summary', '/api/hosts',
  '/api/agents', '/api/agents/scan', '/api/agents/poll', '/api/agents/scan-and-poll',
  '/api/poll/status',
]);

function applySettings(input) {
  const errors = [];
  const values = {};

  if (Object.prototype.hasOwnProperty.call(input, 'host')) {
    const host = asText(input.host);
    if (!host || host.length > 120 || !/^[0-9a-zA-Z.:\-]+$/.test(host)) {
      errors.push('监听地址格式不正确（可填 0.0.0.0、127.0.0.1、IP 或主机名）');
    } else values.host = host;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'port')) {
    const port = asInt(input.port, -1);
    if (port < 1 || port > 65535) errors.push('端口必须是 1-65535 的整数');
    else values.port = port;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'publicBaseUrl')) {
    let url = asText(input.publicBaseUrl).replace(/\/+$/, '');
    if (url) {
      try {
        const u = new URL(url);
        if (u.protocol !== 'http:' && u.protocol !== 'https:') throw new Error('bad protocol');
        if (!u.hostname) throw new Error('bad host');
        url = u.toString().replace(/\/+$/, '');
      } catch {
        errors.push('对外访问地址必须是完整的 http:// 或 https:// 地址');
      }
    }
    values.publicBaseUrl = url;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'staleMinutes')) {
    const m = asInt(input.staleMinutes, -1);
    if (m < 2 || m > 1440) errors.push('离线判定必须是 2-1440 分钟');
    else values.staleMinutes = m;
  }

  if (input.clearDashboardToken === true) {
    values.dashboardToken = '';
  } else if (asText(input.dashboardToken).length > 0) {
    const t = asText(input.dashboardToken);
    if (t.length < 8 || t.length > 200) errors.push('大屏令牌长度需为 8-200 个字符');
    else values.dashboardToken = t;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'discoveryPort')) {
    const p = asInt(input.discoveryPort, -1);
    if (p < 1024 || p > 65535) errors.push('发现端口必须是 1024-65535 的整数');
    else values.discoveryPort = p;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'pollIntervalMinutes')) {
    const m = asInt(input.pollIntervalMinutes, -1);
    if (m < 1 || m > 1440) errors.push('拉取间隔必须是 1-1440 分钟');
    else values.pollIntervalMinutes = m;
  }

  if (Object.prototype.hasOwnProperty.call(input, 'pollEnabled')) {
    values.pollEnabled = input.pollEnabled === true || input.pollEnabled === '1' || input.pollEnabled === 'true';
  }

  if (input.clearAgentToken === true) {
    values.agentToken = '';
  } else if (asText(input.agentToken).length > 0) {
    values.agentToken = asText(input.agentToken);
  }

  if (errors.length) return { ok: false, errors };

  const old = {
    host: config.host,
    port: config.port,
    publicBaseUrl: config.publicBaseUrl,
    dashboardToken: config.dashboardToken,
    staleMinutes: config.staleMinutes,
    discoveryPort: config.discoveryPort,
    agentToken: config.agentToken,
    pollEnabled: config.pollEnabled,
    pollIntervalMinutes: config.pollIntervalMinutes,
  };
  Object.assign(config, values);

  try {
    persistConfig();
  } catch (err) {
    Object.assign(config, old);
    return { ok: false, errors: ['写入 config.json 失败：' + err.message] };
  }

  return {
    ok: true,
    restartRequired: config.host !== old.host || config.port !== old.port,
    dashboardTokenChanged: config.dashboardToken !== old.dashboardToken,
    pollConfigChanged: config.pollEnabled !== old.pollEnabled
      || config.pollIntervalMinutes !== old.pollIntervalMinutes
      || config.discoveryPort !== old.discoveryPort,
  };
}

// ---------------- 报文归一化 ----------------

function normalizeReport(payload, req, bodyText) {
  const device = payload.device || {};
  const risk = payload.risk || {};
  const ports = payload.ports || {};
  const network = device.network || {};
  const addresses = Array.isArray(network.addresses) ? network.addresses : [];
  const primary = addresses.find((a) => a && a.primary) || addresses[0] || {};

  const computerName = asText(device.computerName)
    || decodeHeader(req.headers['x-pst-computer'])
    || '未知主机';

  let deviceId = asText(device.deviceId);
  if (!deviceId) {
    const seed = [computerName, device.serialNumber, primary.mac, primary.address].join('|');
    deviceId = 'pst-' + crypto.createHash('sha1').update(seed).digest('hex').slice(0, 16);
  }

  const items = Array.isArray(ports.items) ? ports.items : [];
  const exposedItems = items.filter((p) => p && p.state === 'exposed');
  const exposed = Number.isFinite(Number(ports.exposed))
    ? asInt(ports.exposed)
    : exposedItems.length;
  const criticalFromItems = exposedItems.filter((p) => p && p.critical).length;
  const criticalCount = Number.isFinite(Number(risk.criticalCount))
    ? asInt(risk.criticalCount)
    : criticalFromItems;

  const collectedAt = asText(payload.collectedAt) || asText(payload.collectedAtText);
  let collectedTs = Date.parse(collectedAt);
  if (!Number.isFinite(collectedTs)) collectedTs = Date.now();

  const reportId = asText(req.headers['x-pst-report-id'])
    || asText(payload.reportId)
    || crypto.randomUUID().replace(/-/g, '');

  return {
    reportId,
    deviceId,
    computerName,
    domain: asText(device.domain),
    currentUser: asText(device.currentUser),
    serialNumber: asText(device.serialNumber),
    osCaption: asText(device.osCaption),
    osVersion: asText(device.osVersion),
    cpuModel: asText(device.cpu && device.cpu.model),
    memoryGb: asNum(device.memory && device.memory.totalGB),
    primaryIp: asText(primary.address),
    primaryMac: asText(network.primaryMac) || asText(primary.mac),
    agentVersion: asText(payload.agent && payload.agent.version),
    collectedAt,
    collectedTs,
    riskScore: Math.max(0, Math.min(100, asInt(risk.score))),
    riskLevel: asText(risk.level) || 'low',
    portsTotal: asInt(ports.total),
    portsBlocked: asInt(ports.blocked),
    portsExposed: exposed,
    criticalCount,
    payload: bodyText,
    clientIp: clientIp(req),
  };
}

// ---------------- 入库 ----------------

const insertReportStmt = db.prepare(`
  INSERT OR IGNORE INTO reports
    (report_id, device_id, computer_name, collected_at, collected_ts, received_at,
     client_ip, risk_score, risk_level, ports_total, ports_blocked, ports_exposed,
     critical_count, payload)
  VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
`);

const insertDeviceStmt = db.prepare(`
  INSERT INTO devices
    (device_id, computer_name, domain, current_user, serial_number, os_caption, os_version,
     cpu_model, memory_gb, primary_ip, primary_mac, agent_version, first_seen, last_seen,
     last_report_id, report_count, risk_score, risk_level, ports_total, ports_blocked,
     ports_exposed, critical_count)
  VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?, ?, ?, ?, ?)
`);

const updateDeviceStmt = db.prepare(`
  UPDATE devices SET
    computer_name = ?, domain = ?, current_user = ?, serial_number = ?, os_caption = ?,
    os_version = ?, cpu_model = ?, memory_gb = ?, primary_ip = ?, primary_mac = ?,
    agent_version = ?, last_seen = ?, last_report_id = ?, risk_score = ?, risk_level = ?,
    ports_total = ?, ports_blocked = ?, ports_exposed = ?, critical_count = ?
  WHERE device_id = ?
`);

const bumpDeviceStmt = db.prepare(`
  UPDATE devices SET report_count = report_count + 1 WHERE device_id = ?
`);

/** 服务端从客户端拉取的报文统一走这里入库（客户端不再主动推送）。 */
function ingestPayload(payload, meta) {
  if (!payload || typeof payload !== 'object') {
    return { ok: false, status: 400, error: 'empty body' };
  }
  const schema = asText(payload.schema);
  if (schema && schema !== 'port-security-tool.device-report') {
    return { ok: false, status: 400, error: 'unsupported schema: ' + schema };
  }

  const req = meta && meta.req ? meta.req : { headers: {}, socket: {} };
  const bodyText = meta && meta.bodyText ? meta.bodyText : JSON.stringify(payload);
  const n = normalizeReport(payload, req, bodyText);
  if (meta && meta.clientIp) n.clientIp = meta.clientIp;
  const now = Date.now();

  db.exec('BEGIN IMMEDIATE');
  try {
    const result = insertReportStmt.run(
      n.reportId, n.deviceId, n.computerName, n.collectedAt, n.collectedTs, now,
      n.clientIp, n.riskScore, n.riskLevel, n.portsTotal, n.portsBlocked,
      n.portsExposed, n.criticalCount, n.payload
    );

    if (result.changes === 0) {
      db.exec('COMMIT');
      return {
        ok: true, duplicate: true, deviceId: n.deviceId, reportId: n.reportId,
        message: 'report already exists',
      };
    }

    const existing = db.prepare('SELECT last_seen FROM devices WHERE device_id = ?').get(n.deviceId);
    if (!existing) {
      insertDeviceStmt.run(
        n.deviceId, n.computerName, n.domain, n.currentUser, n.serialNumber,
        n.osCaption, n.osVersion, n.cpuModel, n.memoryGb, n.primaryIp,
        n.primaryMac, n.agentVersion, n.collectedTs, n.collectedTs,
        n.reportId, n.riskScore, n.riskLevel, n.portsTotal, n.portsBlocked,
        n.portsExposed, n.criticalCount
      );
    } else {
      bumpDeviceStmt.run(n.deviceId);
      if (n.collectedTs >= asInt(existing.last_seen)) {
        updateDeviceStmt.run(
          n.computerName, n.domain, n.currentUser, n.serialNumber, n.osCaption,
          n.osVersion, n.cpuModel, n.memoryGb, n.primaryIp, n.primaryMac,
          n.agentVersion, n.collectedTs, n.reportId, n.riskScore, n.riskLevel,
          n.portsTotal, n.portsBlocked, n.portsExposed, n.criticalCount,
          n.deviceId
        );
      }
    }

    db.exec('COMMIT');
  } catch (err) {
    try { db.exec('ROLLBACK'); } catch { }
    console.error('[ingest] ' + err.message);
    return { ok: false, status: 500, error: 'database error' };
  }

  console.log(`[ingest] ${n.computerName} (${n.primaryIp || '-'}) risk=${n.riskScore}/${n.riskLevel} exposed=${n.portsExposed}`);
  return {
    ok: true, duplicate: false, deviceId: n.deviceId, reportId: n.reportId, receivedAt: now,
  };
}

// ---------------- 局域网发现 / 定时拉取 ----------------

const DISCOVERY_MAGIC = 'PST-DISCOVER-V1';

const upsertAgentStmt = db.prepare(`
  INSERT INTO agents
    (ip, port, device_id, computer_name, user_name, agent_version, token_required,
     first_seen, last_seen, last_poll_at, last_poll_ok, last_poll_msg)
  VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, NULL, NULL, NULL)
  ON CONFLICT(ip) DO UPDATE SET
    port = excluded.port,
    device_id = excluded.device_id,
    computer_name = excluded.computer_name,
    user_name = excluded.user_name,
    agent_version = excluded.agent_version,
    token_required = excluded.token_required,
    last_seen = excluded.last_seen
`);

const markAgentPollStmt = db.prepare(`
  UPDATE agents SET last_poll_at = ?, last_poll_ok = ?, last_poll_msg = ? WHERE ip = ?
`);

// ---------------- 地址工具 ----------------

function ipToInt(parts) {
  return ((parts[0] << 24) >>> 0) + (parts[1] << 16) + (parts[2] << 8) + parts[3];
}
function intToIp(v) {
  return [(v >>> 24) & 255, (v >>> 16) & 255, (v >>> 8) & 255, v & 255].join('.');
}
function parseIp(ip) {
  const parts = asText(ip).split('.').map(Number);
  if (parts.length !== 4) return null;
  if (parts.some((v) => !Number.isInteger(v) || v < 0 || v > 255)) return null;
  return parts;
}

/** 本机各 IPv4 网段（只保留 ≤1024 地址的段，避免扫描过久）。 */
function localCidrs() {
  const list = [];
  try {
    const ifaces = os.networkInterfaces();
    for (const name of Object.keys(ifaces)) {
      for (const ni of ifaces[name] || []) {
        if (ni.family !== 'IPv4' || ni.internal) continue;
        const ipP = parseIp(ni.address);
        const mkP = parseIp(ni.netmask);
        if (!ipP || !mkP) continue;
        let prefix = 0;
        for (const b of mkP) {
          let v = b;
          while (v & 0x80) { prefix++; v = (v << 1) & 0xff; }
        }
        const size = Math.pow(2, 32 - prefix);
        if (size > 1024) continue;
        const net = ipP.map((v, i) => v & mkP[i]);
        list.push({
          start: ipToInt(net),
          end: ipToInt(net) + size - 1,
          cidr: net.join('.') + '/' + prefix,
          broadcast: net.map((v, i) => (v & mkP[i]) | (~mkP[i] & 255)).join('.'),
        });
      }
    }
  } catch { }
  return list;
}

/** 解析 "192.168.1.0/24"、"192.168.1.10-20"、"192.168.1.10" 等写法。 */
function parseRange(spec) {
  const s = asText(spec);
  if (!s) return null;
  try {
    const slash = s.indexOf('/');
    if (slash > 0) {
      const p = parseIp(s.slice(0, slash));
      const prefix = Number(s.slice(slash + 1));
      if (!p || !Number.isInteger(prefix) || prefix < 8 || prefix > 32) return null;
      const size = Math.pow(2, 32 - prefix);
      if (size > 4096) return null;
      const start = ipToInt(p) - (ipToInt(p) % size);
      return { start, end: start + size - 1 };
    }
    const dash = s.indexOf('-');
    if (dash > 0) {
      const a = parseIp(s.slice(0, dash).trim());
      const bRaw = s.slice(dash + 1).trim();
      let b;
      if (bRaw.indexOf('.') < 0) {
        const last = Number(bRaw);
        if (!a || !Number.isInteger(last) || last < 0 || last > 255) return null;
        b = [a[0], a[1], a[2], last];
      } else {
        b = parseIp(bRaw);
      }
      if (!a || !b) return null;
      const start = Math.min(ipToInt(a), ipToInt(b));
      const end = Math.max(ipToInt(a), ipToInt(b));
      if (end - start > 4096) return null;
      return { start, end };
    }
    const one = parseIp(s);
    if (!one) return null;
    return { start: ipToInt(one), end: ipToInt(one) };
  } catch { return null; }
}

/** 广播地址集合：全局广播 + 各网段定向广播。 */
function broadcastTargets() {
  const targets = new Set(['255.255.255.255']);
  for (const c of localCidrs()) targets.add(c.broadcast);
  return [...targets];
}

/** 组播发现组：与客户端 LanAgent.MulticastGroup 保持一致。 */
const DISCOVERY_MCAST_GROUP = '224.0.0.187';

/**
 * 组播发现通道。
 * 广播被交换机/VLAN 隔离或被防火墙拦下时，组播往往仍能穿透——
 * 两者在二层都是泛洪，只是转发规则不同，因此值得作为独立通道并行尝试。
 * 与广播通道共用同一个接收 socket，避免多开端口。
 */
function sendMulticast(socket, buf, port) {
  let sent = false;
  try {
    socket.setMulticastTTL(2);
    socket.setMulticastLoopback(true);
    sent = socket.send(buf, port, DISCOVERY_MCAST_GROUP) >= 0;
  } catch { sent = false; }
  // 组播发送需要显式指定出接口，逐网卡尝试一次
  if (!sent) {
    for (const c of localCidrs()) {
      try {
        socket.setMulticastInterface(c.start);
        socket.send(buf, port, DISCOVERY_MCAST_GROUP);
      } catch { }
    }
  }
}

/** 单播探测地址集合：本机各网段内的主机 + 手工指定范围。 */
function probeTargets(extraSpecs) {
  const set = new Set();
  for (const c of localCidrs()) {
    for (let v = c.start + 1; v < c.end; v++) set.add(intToIp(v));
  }
  for (const spec of (extraSpecs || [])) {
    const r = parseRange(spec);
    if (!r) continue;
    for (let v = r.start; v <= r.end; v++) set.add(intToIp(v));
  }
  return [...set];
}

function agentRecord(data, fallbackIp) {
  // fallbackIp 是本次探测的实际来源地址（UDP 回包源地址 / TCP 探测目标地址），
  // 属于权威值；报文里的 ip 字段由客户端自填，多网卡时可能不准，故以 fallback 优先。
  const ip = asText(fallbackIp) || asText(data.ip);
  // 客户端可能有多张网卡，自报 ip 只是其中之一。把全部候选记下来，
  // 供 TCP 探测阶段按可达性择优，避免「发现了却拉不通」。
  let ips = [];
  if (Array.isArray(data.ips)) {
    for (const v of data.ips) {
      const s = asText(v);
      if (s && ips.indexOf(s) < 0) ips.push(s);
    }
  }
  const selfIp = asText(data.ip);
  if (selfIp && ips.indexOf(selfIp) < 0) ips.push(selfIp);
  return {
    ip,
    ips,
    port: asInt(data.port, config.discoveryPort),
    deviceId: asText(data.deviceId),
    computerName: asText(data.computerName || data.computer || data.name) || ip,
    currentUser: asText(data.user),
    agentVersion: asText(data.version),
    tokenRequired: data.token === true || data.token === '1' || data.token === 'true',
    seenAt: Date.now(),
  };
}

/**
 * 解析 HTTP 响应，取出 pst-agent 的 JSON 体。
 *
 * 两个坑：
 * 1) 响应头与响应体可能分两次到达。若在头后立刻解析，body 尚未到达会解析失败，
 *    把本来可达的客户端误判为不可达。
 * 2) Content-Length 是【字节】数，而 Node 的字符串长度是【字符】数。
 *    响应体含中文时，字符数必然小于字节数，若拿字符串长度与 Content-Length 比较，
 *    会永远等不到"收全"。因此这里全程按 Buffer 字节比较。
 */
function parseAgentBody(buf) {
  if (!Buffer.isBuffer(buf)) buf = Buffer.from(String(buf), 'utf8');
  const sep = Buffer.from('\r\n\r\n', 'ascii');
  const i = buf.indexOf(sep);
  if (i < 0) return null;
  const head = buf.slice(0, i).toString('ascii');
  const body = buf.slice(i + sep.length);
  const m = /content-length:\s*(\d+)/i.exec(head);
  if (m) {
    const need = parseInt(m[1], 10);
    if (body.length < need) return null; // body 未收全（按字节比较）
  }
  try {
    const data = JSON.parse(body.toString('utf8'));
    if (data && data.pst === 'pst-agent') return data;
  } catch { }
  return null;
}

/** TCP 直连探测：绕开 UDP 广播被交换机/防火墙拦截的情况。 */
function tcpPing(ip, port, timeoutMs = 500) {
  return new Promise((resolve) => {
    const socket = new net.Socket();
    let done = false;
    // 累积用 Buffer：Content-Length 是字节数，字符串长度会因多字节字符而偏小
    const chunks = [];
    let total = 0;
    const finish = (v) => {
      if (done) return;
      done = true;
      try { socket.destroy(); } catch { }
      resolve(v);
    };
    socket.setTimeout(timeoutMs);
    socket.once('timeout', () => finish(null));
    socket.once('error', () => finish(null));
    // 客户端写完响应即关闭连接，close 事件可能早于最后一段 data 被派发。
    // 因此 close 时不能直接判失败——若已收到完整响应，应当照常返回。
    socket.once('close', () => finish(parseAgentBody(Buffer.concat(chunks, total))));
    socket.connect(port, ip, () => {
      try {
        socket.write('GET /pst/v1/ping HTTP/1.1\r\nHost: ' + ip + '\r\nConnection: close\r\n\r\n');
      } catch { finish(null); }
    });
    socket.on('data', (chunk) => {
      chunks.push(chunk);
      total += chunk.length;
      if (total > 65536) { finish(null); return; }
      const data = parseAgentBody(Buffer.concat(chunks, total));
      if (data) finish(data);
    });
  });
}

async function runPool(items, limit, worker) {
  const results = [];
  let cursor = 0;
  const runners = [];
  const size = Math.min(limit, Math.max(1, items.length));
  for (let i = 0; i < size; i++) {
    runners.push((async () => {
      while (cursor < items.length) {
        const idx = cursor++;
        try { results[idx] = await worker(items[idx], idx); }
        catch { results[idx] = null; }
      }
    })());
  }
  await Promise.all(runners);
  return results;
}

/**
 * 三路并行发现：
 *  1) UDP 广播（全网 + 各网段定向广播）
 *  2) UDP 单播探测（逐个网段内地址）
 *  3) TCP 端口探测（/pst/v1/ping，免令牌）
 * 任一路命中即算发现，合并结果返回。
 */
async function discoverAgents(opts = {}) {
  const timeoutMs = opts.timeoutMs || 8000;
  const extraSpecs = opts.cidrs || [];
  const port = config.discoveryPort;
  const found = new Map();

  const record = (data, ip) => {
    if (!data || data.pst !== 'pst-agent') return;
    const rec = agentRecord(data, ip);
    if (!rec.ip) return;
    const old = found.get(rec.ip);
    if (!old) { found.set(rec.ip, rec); return; }
    if (!old.deviceId && rec.deviceId) old.deviceId = rec.deviceId;
    if (!old.computerName || old.computerName === old.ip) old.computerName = rec.computerName;
    if (!old.currentUser) old.currentUser = rec.currentUser;
    if (!old.agentVersion) old.agentVersion = rec.agentVersion;
    old.tokenRequired = old.tokenRequired || rec.tokenRequired;
    // 合并候选 IP：不同网卡回包带来的候选互补
    for (const c of rec.ips || []) {
      if (c && old.ips.indexOf(c) < 0) old.ips.push(c);
    }
  };

  // ---- UDP：广播 + 单播 ----
  const udpTask = new Promise((resolve) => {
    let finished = false;
    let timer = null;
    let graceTimer = null;
    const socket = dgram.createSocket('udp4');
    const finish = () => {
      if (finished) return;
      finished = true;
      if (timer) clearTimeout(timer);
      if (graceTimer) clearTimeout(graceTimer);
      try { socket.close(); } catch { }
      resolve();
    };
    socket.on('message', (msg, rinfo) => {
      let data;
      try { data = JSON.parse(msg.toString('utf8')); } catch { return; }
      const before = found.size;
      record(data, rinfo.address);
      // 已收到回应就无需再等满整个超时，留一点时间收尾即可
      if (found.size > before && !graceTimer) graceTimer = setTimeout(finish, 600);
    });
    socket.on('error', () => finish());
    try {
      socket.bind(0, '0.0.0.0', () => {
        try { socket.setBroadcast(true); } catch { }
        // 加入组播组，才能收到客户端的组播响应
        try {
          socket.addMembership(DISCOVERY_MCAST_GROUP, '0.0.0.0');
          socket.setMulticastLoopback(true);
        } catch { }
        const buf = Buffer.from(DISCOVERY_MAGIC, 'utf8');
        // 通道一：广播（全局广播 + 各网段定向广播）
        const list = [...broadcastTargets(), ...probeTargets(extraSpecs)];
        for (const target of list) {
          try { socket.send(buf, port, target); } catch { }
        }
        // 通道二：组播（广播被封禁时的补充通道）
        sendMulticast(socket, buf, port);
        timer = setTimeout(finish, Math.max(1200, Math.min(timeoutMs, 4000)));
      });
    } catch { finish(); }
  });

  // ---- TCP：逐地址探测（先扫网段）----
  const tcpTask = (async () => {
    const list = probeTargets(extraSpecs);
    // 客户端 /pst/v1/ping 的返回体不含本机 IP，必须由探测侧回填，
    // 否则 agentRecord 取不到 ip 会把这条命中直接丢弃。
    const hits = await runPool(list, 128, async (ip) => {
      const data = await tcpPing(ip, port, 500);
      return data ? [ip, data] : null;
    });
    for (const hit of hits) {
      if (hit) record(hit[1], hit[0]);
    }
  })();

  await Promise.all([udpTask, tcpTask]);

  // ---- 第四路：候选 IP 补探 ----
  // 多网卡机器上，UDP 回包可能来自一个服务端连不通的网卡地址，
  // 而客户端自报的 ips 里可能有真正可达的那个。这里对候选地址补一次 TCP 探测，
  // 命中即确认该地址可达。
  const candidates = [];
  const seenCand = new Set();
  for (const rec of found.values()) {
    for (const c of rec.ips || []) {
      if (!c || seenCand.has(c)) continue;
      seenCand.add(c);
      candidates.push(c);
    }
  }
  // tcpVerified 记录经 TCP 实测可达的地址，用于后续择优
  const tcpVerified = new Set();
  for (const rec of found.values()) {
    if (rec.ip) tcpVerified.add(rec.ip);
  }
  if (candidates.length) {
    const candHits = await runPool(candidates, 16, async (ip) => {
      const data = await tcpPing(ip, port, 500);
      return data ? [ip, data] : null;
    });
    for (const hit of candHits) {
      if (!hit) continue;
      const [ip, data] = hit;
      tcpVerified.add(ip);
      const rec = agentRecord(data, ip);
      if (!rec.ip) continue;
      const existing = [...found.values()].find(
        (r) => r.deviceId && rec.deviceId && r.deviceId === rec.deviceId
      );
      if (existing) {
        // 候选地址可达：并入该设备的候选 IP 集合，最终择优时优先用它
        if (!existing.ips.includes(ip)) existing.ips.push(ip);
      } else {
        record(data, ip);
      }
    }
  }

  // ---- 按设备归并 ----
  // 同一台机器可能有多个网卡地址，扫描时会被记成多条记录。
  // 这里按 deviceId 归并为一条，并择优选取连接地址：
  // TCP 实测可达的地址优先，其次取 UDP 回包源地址。
  const byDevice = new Map();
  for (const rec of found.values()) {
    const key = rec.deviceId || ('ip:' + rec.ip);
    const old = byDevice.get(key);
    if (!old) { byDevice.set(key, rec); continue; }
    for (const c of rec.ips || []) {
      if (c && old.ips.indexOf(c) < 0) old.ips.push(c);
    }
    old.tokenRequired = old.tokenRequired || rec.tokenRequired;
    old.deviceId = old.deviceId || rec.deviceId;
    old.computerName = old.computerName || rec.computerName;
    old.currentUser = old.currentUser || rec.currentUser;
    old.agentVersion = old.agentVersion || rec.agentVersion;
    const oldRank = tcpVerified.has(old.ip) ? 2 : 1;
    const newRank = tcpVerified.has(rec.ip) ? 2 : 1;
    if (newRank > oldRank) {
      old.ip = rec.ip;
      old.port = rec.port;
    }
  }
  return [...byDevice.values()].sort((a, b) => a.ip.localeCompare(b.ip));
}

function saveAgents(found) {
  const now = Date.now();
  try {
    for (const a of found) {
      // 同一设备可能换过 IP（或有多张网卡）。旧 IP 记录若留着，
      // 会在客户端列表里变成「同一台机器出现多次」，还会被定时拉取反复尝试。
      // 这里按 deviceId 清掉同设备的其它 IP 记录，只保留本次可达的这一条。
      if (a.deviceId) {
        try {
          db.prepare('DELETE FROM agents WHERE device_id = ? AND ip <> ?').run(a.deviceId, a.ip);
        } catch { }
      }
      upsertAgentStmt.run(
        a.ip, a.port, a.deviceId, a.computerName, a.currentUser, a.agentVersion,
        a.tokenRequired ? 1 : 0, now, now
      );
    }
  } catch (err) {
    console.error('[discover] ' + err.message);
  }
  return found.length;
}

function listAgents() {
  const now = Date.now();
  return db.prepare('SELECT * FROM agents ORDER BY last_seen DESC, ip ASC').all().map((a) => ({
    ip: a.ip,
    port: a.port,
    deviceId: a.device_id || '',
    computerName: a.computer_name || a.ip,
    currentUser: a.user_name || '',
    agentVersion: a.agent_version || '',
    tokenRequired: !!a.token_required,
    firstSeen: a.first_seen,
    lastSeen: a.last_seen,
    alive: now - a.last_seen <= 10 * 60000,
    lastPollAt: a.last_poll_at || null,
    lastPollOk: a.last_poll_ok == null ? null : !!a.last_poll_ok,
    lastPollMsg: a.last_poll_msg || '',
  }));
}

/** 从一台客户端拉取最新采集报文并入库。 */
async function pollOne(agent) {
  const url = `http://${agent.ip}:${agent.port}/pst/v1/device?refresh=1`;
  try {
    const headers = { Accept: 'application/json' };
    if (config.agentToken) headers['X-Api-Token'] = config.agentToken;
    const res = await fetch(url, { headers, signal: AbortSignal.timeout(12000) });
    if (!res.ok) throw new Error('HTTP ' + res.status);
    const text = await res.text();
    const payload = JSON.parse(text);
    const result = ingestPayload(payload, { clientIp: agent.ip, bodyText: text });
    if (!result.ok) throw new Error(result.error || '入库失败');
    markAgentPollStmt.run(Date.now(), 1, result.duplicate ? '数据未变化' : '拉取成功', agent.ip);
    return { ip: agent.ip, computerName: agent.computer_name || agent.ip, ok: true,
      message: result.duplicate ? '数据未变化' : '拉取成功', deviceId: result.deviceId };
  } catch (err) {
    const message = String(err && err.message ? err.message : err).slice(0, 200);
    markAgentPollStmt.run(Date.now(), 0, message, agent.ip);
    console.error(`[poll] ${agent.ip}: ${message}`);
    return { ip: agent.ip, computerName: agent.computer_name || agent.ip, ok: false, message };
  }
}

async function pollAgents() {
  const agents = db.prepare('SELECT * FROM agents ORDER BY ip').all();
  const results = [];
  for (let i = 0; i < agents.length; i += 8) {
    const batch = agents.slice(i, i + 8);
    const rows = await Promise.all(batch.map((a) => pollOne(a)));
    results.push(...rows);
  }
  const success = results.filter((r) => r.ok).length;
  return {
    ok: true,
    total: agents.length,
    success,
    failed: results.length - success,
    results,
    at: Date.now(),
  };
}

let pollBusy = false;
const pollState = { lastRunAt: null, lastResult: null };

/** doScan=true 时先重新发现一遍，再加拉已知客户端。 */
async function runPollCycle(doScan) {
  if (pollBusy) return { ok: false, error: '上一轮拉取仍在进行中' };
  pollBusy = true;
  try {
    let discovered = 0;
    if (doScan) discovered = saveAgents(await discoverAgents({ timeoutMs: 7000 }));
    const result = await pollAgents();
    pollState.lastRunAt = result.at;
    pollState.lastResult = { total: result.total, success: result.success, failed: result.failed };
    return Object.assign({ ok: true, discovered }, result);
  } finally {
    pollBusy = false;
  }
}

let pollTimer = null;
function restartPollTimer() {
  if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
  if (!config.pollEnabled) return;
  const ms = config.pollIntervalMinutes * 60000;
  pollTimer = setInterval(() => {
    runPollCycle(true).catch((err) => console.error('[poll] ' + err.message));
  }, ms);
  console.log(`[poll] 定时拉取已启用：每 ${config.pollIntervalMinutes} 分钟扫描并拉取客户端数据`);
}

// ---------------- 查询 ----------------

function getSummary() {
  const now = Date.now();
  const staleMs = config.staleMinutes * 60000;
  const devices = db.prepare('SELECT * FROM devices').all();

  let online = 0;
  let high = 0;
  let medium = 0;
  let low = 0;
  let exposedTotal = 0;
  let criticalTotal = 0;
  let scoreSum = 0;

  for (const d of devices) {
    const isOnline = now - asInt(d.last_seen) <= staleMs;
    if (isOnline) online++;
    if (d.risk_level === 'high') high++;
    else if (d.risk_level === 'medium') medium++;
    else low++;
    exposedTotal += asInt(d.ports_exposed);
    criticalTotal += asInt(d.critical_count);
    scoreSum += asInt(d.risk_score);
  }

  const latestStmt = db.prepare(
    'SELECT payload FROM reports WHERE device_id = ? ORDER BY collected_ts DESC LIMIT 1'
  );
  const portMap = new Map();
  for (const d of devices) {
    const row = latestStmt.get(d.device_id);
    if (!row) continue;
    let report;
    try { report = JSON.parse(row.payload); } catch { continue; }
    const items = report && report.ports && Array.isArray(report.ports.items)
      ? report.ports.items : [];
    for (const p of items) {
      if (!p || p.state !== 'exposed') continue;
      const key = String(p.port);
      const cur = portMap.get(key) || {
        port: asInt(p.port),
        service: asText(p.service) || '-',
        critical: !!p.critical,
        hosts: 0,
      };
      cur.hosts++;
      portMap.set(key, cur);
    }
  }
  const topPorts = [...portMap.values()]
    .sort((a, b) => (b.hosts - a.hosts) || (a.port - b.port))
    .slice(0, 10);

  const hourMs = 3600000;
  const nowHour = Math.floor(now / hourMs) * hourMs;
  const start = nowHour - 23 * hourMs;
  const trendRows = db.prepare(
    'SELECT collected_ts FROM reports WHERE collected_ts >= ?'
  ).all(start);
  const trend = Array.from({ length: 24 }, (_, i) => ({
    t: start + i * hourMs,
    count: 0,
  }));
  for (const r of trendRows) {
    const idx = Math.floor((asInt(r.collected_ts) - start) / hourMs);
    if (idx >= 0 && idx < 24) trend[idx].count++;
  }

  const recent = db.prepare(`
    SELECT report_id, device_id, computer_name, collected_at, collected_ts,
           risk_score, risk_level, ports_exposed, critical_count
    FROM reports ORDER BY collected_ts DESC, id DESC LIMIT 8
  `).all();

  const lastSeen = devices.reduce((m, d) => Math.max(m, asInt(d.last_seen)), 0);

  return {
    generatedAt: now,
    staleMinutes: config.staleMinutes,
    totals: {
      hosts: devices.length,
      online,
      offline: Math.max(0, devices.length - online),
      reports: db.prepare('SELECT COUNT(*) AS n FROM reports').get().n,
      exposedPorts: exposedTotal,
      criticalExposed: criticalTotal,
      avgScore: devices.length ? Math.round(scoreSum / devices.length) : 0,
    },
    risk: { high, medium, low },
    topPorts,
    trend,
    recent,
    lastSeen: lastSeen || null,
  };
}

function listHosts(url) {
  const now = Date.now();
  const staleMs = config.staleMinutes * 60000;
  const q = asText(url.searchParams.get('q')).toLowerCase();
  const risk = asText(url.searchParams.get('risk')).toLowerCase();
  const status = asText(url.searchParams.get('status')).toLowerCase();

  let rows = db.prepare(`
    SELECT * FROM devices
    ORDER BY risk_score DESC, last_seen DESC, computer_name ASC
  `).all().map((d) => ({
    deviceId: d.device_id,
    computerName: d.computer_name,
    domain: d.domain,
    currentUser: d.current_user,
    serialNumber: d.serial_number,
    osCaption: d.os_caption,
    osVersion: d.os_version,
    cpuModel: d.cpu_model,
    memoryGb: d.memory_gb,
    primaryIp: d.primary_ip,
    primaryMac: d.primary_mac,
    agentVersion: d.agent_version,
    firstSeen: d.first_seen,
    lastSeen: d.last_seen,
    reportCount: d.report_count,
    riskScore: d.risk_score,
    riskLevel: d.risk_level,
    portsTotal: d.ports_total,
    portsBlocked: d.ports_blocked,
    portsExposed: d.ports_exposed,
    criticalCount: d.critical_count,
    online: now - d.last_seen <= staleMs,
  }));

  if (q) {
    rows = rows.filter((d) => [
      d.computerName, d.primaryIp, d.primaryMac, d.currentUser, d.domain,
      d.serialNumber, d.osCaption,
    ].some((v) => asText(v).toLowerCase().includes(q)));
  }
  if (risk && risk !== 'all') rows = rows.filter((d) => d.riskLevel === risk);
  if (status === 'online') rows = rows.filter((d) => d.online);
  if (status === 'offline') rows = rows.filter((d) => !d.online);
  return rows;
}

function getHost(deviceId) {
  const d = db.prepare('SELECT * FROM devices WHERE device_id = ?').get(deviceId);
  if (!d) return null;
  const reportRow = db.prepare(
    'SELECT * FROM reports WHERE device_id = ? ORDER BY collected_ts DESC LIMIT 1'
  ).get(deviceId);
  const history = db.prepare(`
    SELECT report_id, collected_at, collected_ts, risk_score, risk_level,
           ports_total, ports_blocked, ports_exposed, critical_count
    FROM reports WHERE device_id = ? ORDER BY collected_ts DESC LIMIT 30
  `).all(deviceId).reverse();

  let report = null;
  if (reportRow) {
    try { report = JSON.parse(reportRow.payload); } catch { }
  }

  return {
    device: {
      deviceId: d.device_id,
      computerName: d.computer_name,
      domain: d.domain,
      currentUser: d.current_user,
      serialNumber: d.serial_number,
      osCaption: d.os_caption,
      osVersion: d.os_version,
      cpuModel: d.cpu_model,
      memoryGb: d.memory_gb,
      primaryIp: d.primary_ip,
      primaryMac: d.primary_mac,
      agentVersion: d.agent_version,
      firstSeen: d.first_seen,
      lastSeen: d.last_seen,
      reportCount: d.report_count,
      riskScore: d.risk_score,
      riskLevel: d.risk_level,
      portsTotal: d.ports_total,
      portsBlocked: d.ports_blocked,
      portsExposed: d.ports_exposed,
      criticalCount: d.critical_count,
      online: Date.now() - d.last_seen <= config.staleMinutes * 60000,
    },
    report,
    history,
  };
}

// ---------------- 静态文件 ----------------

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.js': 'application/javascript; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.ico': 'image/x-icon',
  '.woff2': 'font/woff2',
};

function serveStatic(req, res, pathname) {
  let rel = pathname === '/' ? 'index.html' : pathname.replace(/^\/+/, '');
  let file = path.normalize(path.join(PUBLIC_DIR, rel));
  if (!file.startsWith(PUBLIC_DIR)) {
    res.writeHead(403); res.end('forbidden'); return;
  }
  if (!fs.existsSync(file) || fs.statSync(file).isDirectory()) {
    file = path.join(PUBLIC_DIR, 'index.html');
  }
  const ext = path.extname(file).toLowerCase();
  const data = fs.readFileSync(file);
  res.writeHead(200, {
    'Content-Type': MIME[ext] || 'application/octet-stream',
    'Content-Length': data.length,
    'Cache-Control': ext === '.html' ? 'no-store' : 'no-cache',
  });
  res.end(data);
}

// ---------------- HTTP ----------------

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, `http://${req.headers.host || 'localhost'}`);
  const pathname = url.pathname;

  try {
    if (req.method === 'OPTIONS') {
      res.writeHead(204, {
        'Access-Control-Allow-Origin': '*',
        'Access-Control-Allow-Headers': 'Content-Type, Authorization, X-PST-Report-Id, X-PST-Computer, X-PST-Schema, X-Dashboard-Token',
        'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
      });
      res.end();
      return;
    }

    if (req.method === 'POST' && (
      pathname === '/api/v1/reports'
      || pathname === '/api/report'
      || pathname === '/report'
    )) {
      // 客户端不再主动推送：数据只从「扫描发现 → 主动拉取」通道进入
      sendJson(res, 410, {
        ok: false,
        error: '客户端主动上传通道已停用，请由服务端在「客户端发现与拉取」页扫描并拉取数据',
      });
      return;
    }

    if (req.method === 'GET' && pathname === '/api/health') {
      sendJson(res, 200, { ok: true, now: Date.now(), version: 1 });
      return;
    }

    if (req.method === 'GET' && pathname === '/api/config') {
      sendJson(res, 200, {
        authRequired: !!config.dashboardToken,
        staleMinutes: config.staleMinutes,
        schema: 'port-security-tool.device-report/1.0',
      });
      return;
    }

    if (pathname.startsWith('/api/')) {
      if (!dashboardAllowed(req, url)) {
        sendJson(res, 401, { ok: false, error: 'dashboard token required' });
        return;
      }

      if (req.method === 'GET' && pathname === '/api/settings') {
        sendJson(res, 200, settingsPayload(req));
        return;
      }

      if (req.method === 'POST' && pathname === '/api/settings') {
        const body = await readBody(req, 1024 * 1024);
        let input;
        try { input = JSON.parse(body); } catch { input = null; }
        if (!input || typeof input !== 'object') {
          sendJson(res, 400, { ok: false, errors: ['请求体不是有效 JSON'] });
          return;
        }
        const result = applySettings(input);
        if (!result.ok) {
          sendJson(res, 400, { ok: false, errors: result.errors });
          return;
        }
        if (result.pollConfigChanged) restartPollTimer();
        sendJson(res, 200, {
          ok: true,
          restartRequired: result.restartRequired,
          dashboardTokenChanged: result.dashboardTokenChanged,
          pollConfigChanged: result.pollConfigChanged,
          settings: settingsPayload(req),
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/api/agents') {
        sendJson(res, 200, { agents: listAgents(), discoveryPort: config.discoveryPort });
        return;
      }

      if (req.method === 'POST' && pathname === '/api/agents/scan') {
        let cidrs = [];
        try {
          const body = await readBody(req, 256 * 1024);
          if (body) {
            const input = JSON.parse(body);
            if (input && Array.isArray(input.cidrs)) cidrs = input.cidrs.map(asText).filter(Boolean).slice(0, 16);
          }
        } catch { }
        const started = Date.now();
        const found = await discoverAgents({ timeoutMs: 8000, cidrs });
        const count = saveAgents(found);
        sendJson(res, 200, {
          ok: true,
          count,
          targets: {
            broadcasts: broadcastTargets(),
            cidrs: localCidrs().map((c) => c.cidr),
            probed: probeTargets(cidrs).length,
          },
          agents: listAgents(),
          elapsedMs: Date.now() - started,
          at: Date.now(),
        });
        return;
      }

      if (req.method === 'POST' && pathname === '/api/agents/poll') {
        let only = '';
        try {
          const body = await readBody(req, 64 * 1024);
          if (body) only = asText(JSON.parse(body).only);
        } catch { }
        if (only) {
          const agent = db.prepare('SELECT * FROM agents WHERE ip = ?').get(only);
          if (!agent) {
            sendJson(res, 404, { ok: false, error: '客户端不在发现列表中' });
            return;
          }
          const row = await pollOne(agent);
          sendJson(res, row.ok ? 200 : 502, {
            ok: row.ok, total: 1, success: row.ok ? 1 : 0,
            failed: row.ok ? 0 : 1, results: [row], at: Date.now(),
            agents: listAgents(),
          });
          return;
        }
        const result = await runPollCycle(false);
        result.agents = listAgents();
        sendJson(res, result.ok ? 200 : 409, result);
        return;
      }

      if (req.method === 'POST' && pathname === '/api/agents/scan-and-poll') {
        const result = await runPollCycle(true);
        result.agents = listAgents();
        sendJson(res, result.ok ? 200 : 409, result);
        return;
      }

      if (req.method === 'GET' && pathname === '/api/poll/status') {
        sendJson(res, 200, {
          enabled: config.pollEnabled,
          intervalMinutes: config.pollIntervalMinutes,
          discoveryPort: config.discoveryPort,
          running: pollBusy,
          lastRunAt: pollState.lastRunAt,
          lastResult: pollState.lastResult,
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/api/summary') {
        sendJson(res, 200, getSummary());
        return;
      }
      if (req.method === 'GET' && pathname === '/api/hosts') {
        sendJson(res, 200, { hosts: listHosts(url) });
        return;
      }
      const hostMatch = pathname.match(/^\/api\/hosts\/([^/]+)$/);
      if (req.method === 'GET' && hostMatch) {
        const data = getHost(decodeURIComponent(hostMatch[1]));
        if (!data) sendJson(res, 404, { ok: false, error: 'host not found' });
        else sendJson(res, 200, data);
        return;
      }
      sendJson(res, 404, { ok: false, error: 'not found' });
      return;
    }

    if (req.method === 'GET' || req.method === 'HEAD') {
      serveStatic(req, res, pathname);
      return;
    }

    sendJson(res, 405, { ok: false, error: 'method not allowed' });
  } catch (err) {
    console.error('[http] ' + (err && err.stack ? err.stack : err));
    if (!res.headersSent) sendJson(res, 500, { ok: false, error: 'internal error' });
    else try { res.end(); } catch { }
  }
});

server.listen(config.port, config.host, () => {
  restartPollTimer();
  const shownHost = config.host === '0.0.0.0' ? 'localhost' : config.host;
  console.log('');
  console.log('  PST 终端安全运营中心');
  console.log('  ----------------------------------------');
  console.log('  数据大屏 : http://' + shownHost + ':' + config.port + '/');
  console.log('  数据来源 : 局域网扫描发现 + 服务端主动拉取（客户端不再主动推送）');
  console.log('  数据库   : ' + DB_PATH);
  console.log('  拉取令牌 : ' + (config.agentToken ? '已配置' : '未配置（客户端可免令牌被拉取）'));
  console.log('  大屏令牌 : ' + (config.dashboardToken ? '已启用' : '未启用（局域网可直接访问）'));
  console.log('  发现端口 : UDP ' + config.discoveryPort + '（客户端需开启局域网代理）');
  console.log('  定时拉取 : ' + (config.pollEnabled ? '每 ' + config.pollIntervalMinutes + ' 分钟' : '未启用'));
  console.log('  ----------------------------------------');
  console.log('');
});

process.on('SIGINT', () => {
  try { if (pollTimer) clearInterval(pollTimer); } catch { }
  try { db.close(); } catch { }
  process.exit(0);
});
