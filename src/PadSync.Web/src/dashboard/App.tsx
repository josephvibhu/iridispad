import React, { useEffect, useRef, useState } from 'react';
import {
  Battery,
  BatteryCharging,
  Bluetooth,
  CheckCircle2,
  Cpu,
  Gamepad2,
  Lock,
  Palette,
  Power,
  QrCode,
  RefreshCw,
  ShieldCheck,
  Smartphone,
  Sparkles,
  Trash2,
  Unlock,
  Usb,
  Wifi,
  Wrench,
  Zap,
  AlertTriangle,
  ArrowUpDown,
} from 'lucide-react';
import {
  ControllerSlotDto,
  HubStateSnapshot,
  PS4_SWATCHES,
  VirtualTargetMode,
} from '../shared/types';

async function postJson(url: string, body?: unknown) {
  const res = await fetch(url, {
    method: 'POST',
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  try {
    return JSON.parse(text);
  } catch {
    return { ok: res.ok };
  }
}

export default function App() {
  const [state, setState] = useState<HubStateSnapshot | null>(null);
  const [wsConnected, setWsConnected] = useState(false);
  const [btBusy, setBtBusy] = useState(false);
  const [btMessage, setBtMessage] = useState<string | null>(null);
  const [usbBusy, setUsbBusy] = useState(false);
  const [usbMessage, setUsbMessage] = useState<string | null>(null);
  const [swapSelection, setSwapSelection] = useState<string | null>(null);
  const wsRef = useRef<WebSocket | null>(null);

  useEffect(() => {
    let alive = true;
    let retryTimer: number | undefined;

    const loadInitial = async () => {
      try {
        const res = await fetch('/api/state');
        if (res.ok && alive) setState(await res.json());
      } catch {
        // retry via WS
      }
    };

    const connectWs = () => {
      if (!alive) return;
      const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
      const ws = new WebSocket(`${proto}//${location.host}/ws/dashboard`);
      wsRef.current = ws;

      ws.onopen = () => {
        if (alive) setWsConnected(true);
      };
      ws.onmessage = (ev) => {
        if (!alive) return;
        try {
          setState(JSON.parse(ev.data));
        } catch {
          // ignore
        }
      };
      ws.onclose = () => {
        if (!alive) return;
        setWsConnected(false);
        retryTimer = window.setTimeout(connectWs, 1500);
      };
    };

    loadInitial();
    connectWs();

    return () => {
      alive = false;
      if (retryTimer) clearTimeout(retryTimer);
      wsRef.current?.close();
    };
  }, []);

  const handleRepairPair = async () => {
    setBtBusy(true);
    setBtMessage('Purging stale PS4 profiles & scanning Bluetooth (hold SHARE + PS until lightbar double-flashes)...');
    try {
      const res = await postJson('/api/bluetooth/repair-pair');
      setBtMessage(res.summary || 'Bluetooth repair finished.');
    } catch {
      setBtMessage('Failed to reach IridisPad Bluetooth service.');
    } finally {
      setBtBusy(false);
    }
  };

  const handleSwapClick = async (slotId: string) => {
    if (!swapSelection) {
      setSwapSelection(slotId);
      return;
    }
    if (swapSelection === slotId) {
      setSwapSelection(null);
      return;
    }
    await postJson('/api/slots/swap', { slotIdA: swapSelection, slotIdB: slotId });
    setSwapSelection(null);
  };

  if (!state) {
    return (
      <div className="app-shell">
        <div className="panel" style={{ textAlign: 'center', padding: 48 }}>
          <img src="/icon-192.png" alt="IridisPad" style={{ width: 64, height: 64, borderRadius: 16, marginBottom: 14 }} />
          <h2>Connecting to IridisPad...</h2>
          <p className="panel-subtitle" style={{ marginTop: 6 }}>
            Make sure IridisPad is running on this Windows PC.
          </p>
        </div>
      </div>
    );
  }

  const { system, slots, profiles, activeProfileId, bluetoothDevices, recentLogs } = state;
  const nextAutoSlot = Math.min(system.maxSlots, slots.length + 1);
  const nextAutoColor = PS4_SWATCHES[(nextAutoSlot - 1) % PS4_SWATCHES.length];
  const zombieCount = bluetoothDevices.filter((d) => d.isStaleZombie).length;

  return (
    <div className="app-shell">
      {/* Top Status Bar */}
      <header className="topbar">
        <div className="brand">
          <div className="brand-icon">
            <img src="/icon-192.png" alt="IridisPad" style={{ width: 42, height: 42, borderRadius: 12, display: 'block' }} />
          </div>
          <div>
            <h1 className="iris-wordmark">IridisPad</h1>
            <p>PS4 Bluetooth Auto-Repair • Calibrated Lightbar Sync • WebRTC UDP Mobile Gamepad</p>
          </div>
        </div>

        <div className="status-pills">
          <span className={`pill ${wsConnected ? 'ok' : 'err'}`}>
            <Zap size={13} />
            {wsConnected ? 'Hub Live' : 'Reconnecting'}
          </span>

          <span className={`pill ${system.viGEmAvailable ? 'ok' : 'warn'}`}>
            <Cpu size={13} />
            {system.viGEmAvailable ? 'ViGEmBus Ready' : 'ViGEmBus Missing'}
          </span>

          <span className={`pill ${system.bluetoothRadioAvailable ? 'info' : 'warn'}`}>
            <Bluetooth size={13} />
            {system.bluetoothRadioAvailable ? 'Bluetooth ON' : 'No BT Radio'}
          </span>

          <span className="pill info">
            <Gamepad2 size={13} />
            {system.physicalCount} Physical + {system.mobileCount} Mobile / {system.maxSlots}
          </span>

          <a className="btn btn-primary btn-sm" href="/arena.html" target="_blank" rel="noreferrer">
            <Gamepad2 size={14} /> 4P Test Arena
          </a>

          <button className="btn btn-sm" onClick={() => postJson('/api/refresh')}>
            <RefreshCw size={14} /> Refresh
          </button>
        </div>
      </header>

      {/* ViGEmBus Warning Banner if driver missing */}
      {!system.viGEmAvailable && (
        <div className="alert-banner">
          <div>
            <strong>ViGEmBus Driver Needed for Virtual Mobile Controllers</strong>
            <p>
              Physical PS4 Bluetooth repair & lightbar colors already work, but spawning virtual Xbox 360 / DS4 pads
              for mobile phones requires the free open-source Nefarius ViGEmBus driver.
            </p>
          </div>
          <div style={{ display: 'flex', gap: 8 }}>
            <a
              className="btn btn-primary btn-sm"
              href="https://github.com/nefarius/ViGEmBus/releases"
              target="_blank"
              rel="noreferrer"
            >
              Download ViGEmBus
            </a>
            <button className="btn btn-sm" onClick={() => postJson('/api/vigem/retry')}>
              Re-check Driver
            </button>
          </div>
        </div>
      )}

      <div className="main-grid">
        {/* LEFT COLUMN: Profiles, Active Slots, Bluetooth Repair, Logs */}
        <div>
          {/* Game Profiles */}
          <section className="panel">
            <div className="panel-header">
              <div>
                <div className="panel-title">
                  <Sparkles size={17} color="#60a5fa" />
                  Game &amp; Controller Mode
                  {system.autoProfileMode ? (
                    <span className="pill ok" style={{ marginLeft: 6, padding: '2px 9px', fontSize: '0.7rem' }}>
                      Auto Mode: ON
                    </span>
                  ) : (
                    <span className="pill warn" style={{ marginLeft: 6, padding: '2px 9px', fontSize: '0.7rem' }}>
                      Manual Override
                    </span>
                  )}
                  {system.detectedGameName && (
                    <span className="pill info" style={{ marginLeft: 6, padding: '2px 9px', fontSize: '0.7rem' }}>
                      Running: {system.detectedGameName}
                    </span>
                  )}
                </div>
                <div className="panel-subtitle">
                  Automatically selects optimal PS4 + Mobile + BT Poll settings based on connected controllers. Click any card for Manual Override.
                </div>
              </div>
              {!system.autoProfileMode && (
                <button
                  className="btn btn-primary btn-sm"
                  onClick={() => postJson('/api/settings/auto-profile', { enabled: true })}
                >
                  Return to Auto Mode
                </button>
              )}
            </div>

            <div className="profile-grid">
              {profiles.map((p) => (
                <button
                  key={p.id}
                  className={`profile-card ${p.id === activeProfileId ? 'active' : ''}`}
                  onClick={() => postJson(`/api/profile/${p.id}`)}
                >
                  <span className="profile-tag">{p.platformTag}</span>
                  <h3>{p.name}</h3>
                  <p>{p.description}</p>
                </button>
              ))}
            </div>
          </section>

          {/* Active Controller Slots */}
          <section className="panel">
            <div className="panel-header">
              <div>
                <div className="panel-title">
                  <Palette size={17} color="#e040fb" />
                  Active Controllers & Lightbar Sync ({slots.length})
                </div>
                <div className="panel-subtitle">
                  Change colors live on both physical PS4 lightbars and connected phones. Click Swap to reorder P1–P4.
                </div>
              </div>
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                {swapSelection && (
                  <button className="btn btn-sm btn-danger" onClick={() => setSwapSelection(null)}>
                    Cancel Swap
                  </button>
                )}
                {slots.some((s) => s.kind === 'PhysicalDs4' && s.transport === 'Bluetooth') && (
                  <button
                    className="btn btn-sm btn-danger"
                    title="Turn off all wireless Bluetooth PS4 controllers cleanly (keeps pairings intact)"
                    onClick={() => postJson('/api/bluetooth/power-off-all')}
                  >
                    <Power size={13} /> Power Off All Wireless
                  </button>
                )}
                <button className="btn btn-sm" onClick={() => postJson('/api/slots/reset-colors')}>
                  Reset All to Auto
                </button>
              </div>
            </div>

            {slots.length === 0 ? (
              <div className="empty-slots">
                <Gamepad2 size={36} style={{ marginBottom: 8, opacity: 0.6 }} />
                <p style={{ fontWeight: 600, color: '#e2e8f0' }}>No controllers connected yet</p>
                <p style={{ fontSize: '0.82rem', marginTop: 4 }}>
                  Plug in or pair a PS4 controller below, or scan the QR code on your phone to join as Player 1!
                </p>
              </div>
            ) : (
              <div className="slots-grid">
                {slots.map((slot) => (
                  <SlotCard
                    key={slot.id}
                    slot={slot}
                    isSwapSource={swapSelection === slot.id}
                    isSwapActive={swapSelection !== null}
                    onSwapClick={() => handleSwapClick(slot.id)}
                  />
                ))}
              </div>
            )}
          </section>

          {/* PS4 Bluetooth Scan & Pair Center (Explicit Scan Mode Only) */}
          <section className="panel">
            <div className="panel-header">
              <div>
                <div className="panel-title">
                  <Bluetooth size={17} color="#38bdf8" />
                  PS4 Bluetooth Scan &amp; Pair
                  {system.scanModeActive ? (
                    <span className="pill ok" style={{ marginLeft: 6, padding: '2px 8px', fontSize: '0.7rem' }}>
                      Scan Mode Active ({system.scanSecondsRemaining}s)
                    </span>
                  ) : (
                    <span className="pill" style={{ marginLeft: 6, padding: '2px 8px', fontSize: '0.7rem', opacity: 0.8 }}>
                      Idle (No Auto-Pair)
                    </span>
                  )}
                  {zombieCount > 0 && (
                    <span className="pill warn" style={{ marginLeft: 6 }}>
                      <AlertTriangle size={12} /> {zombieCount} Stale/Ghost
                    </span>
                  )}
                </div>
                <div className="panel-subtitle">
                  New controllers only pair while Scan Mode is active — zero background auto-pairing. Click Scan, then hold SHARE+PS (or tap PS).
                </div>
              </div>

              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                {system.scanModeActive || btBusy ? (
                  <button
                    className="btn btn-danger"
                    onClick={async () => {
                      await postJson('/api/bluetooth/scan-stop');
                      setBtBusy(false);
                      setBtMessage('Scan Mode stopped.');
                    }}
                  >
                    Stop Scan {system.scanSecondsRemaining > 0 ? `(${system.scanSecondsRemaining}s)` : ''}
                  </button>
                ) : (
                  <button
                    className="btn btn-primary"
                    onClick={handleRepairPair}
                  >
                    <Wrench size={15} />
                    Start Scan &amp; Pair PS4
                  </button>
                )}
                <button
                  className="btn"
                  disabled={btBusy || system.scanModeActive}
                  onClick={async () => {
                    const r = await postJson('/api/bluetooth/purge-stale');
                    setBtMessage(`Purged ${r.removed ?? 0} stale/ghost PS4 Bluetooth pairing(s).`);
                  }}
                >
                  <Trash2 size={14} /> Forget Stale / Ghost
                </button>
                <button className="btn btn-sm" onClick={() => postJson('/api/bluetooth/refresh')}>
                  <RefreshCw size={14} />
                </button>
              </div>
            </div>

            {(system.scanStatusMessage || btMessage) && (
              <div
                style={{
                  padding: '10px 12px',
                  borderRadius: 10,
                  background: 'rgba(56, 189, 248, 0.1)',
                  border: '1px solid rgba(56, 189, 248, 0.3)',
                  fontSize: '0.82rem',
                  color: '#bae6fd',
                  marginBottom: 12,
                }}
              >
                {system.scanStatusMessage || btMessage}
              </div>
            )}

            {/* Live Bluetooth Radio Health Bar */}
            {system.bluetoothHealth && (
              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  gap: 10,
                  flexWrap: 'wrap',
                  padding: '9px 12px',
                  borderRadius: 10,
                  marginBottom: 12,
                  background: 'rgba(15, 23, 42, 0.72)',
                  border: `1px solid ${
                    system.bluetoothHealth.rating === 'Congested'
                      ? 'rgba(251, 113, 133, 0.45)'
                      : system.bluetoothHealth.rating === 'Moderate'
                      ? 'rgba(251, 191, 36, 0.45)'
                      : 'rgba(74, 222, 128, 0.32)'
                  }`,
                  fontSize: '0.78rem',
                }}
              >
                <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                  <span
                    className={`pill ${
                      system.bluetoothHealth.rating === 'Congested'
                        ? 'err'
                        : system.bluetoothHealth.rating === 'Moderate'
                        ? 'warn'
                        : 'ok'
                    }`}
                    style={{ padding: '2px 9px', fontSize: '0.7rem' }}
                  >
                    BT Health: {system.bluetoothHealth.rating}
                  </span>
                  <span style={{ color: '#cbd5e1' }}>
                    {system.bluetoothHealth.connectedBtCount} BT + {system.bluetoothHealth.wiredUsbCount} Wired •{' '}
                    <strong>{system.bluetoothHealth.effectivePollHz}Hz</strong>
                  </span>
                </div>
                <span style={{ color: 'var(--text-muted)', fontSize: '0.74rem' }}>
                  {system.bluetoothHealth.advice}
                </span>
              </div>
            )}

            <div className="bt-list">
              {bluetoothDevices.filter((d) => d.isDs4Candidate).length === 0 ? (
                <div style={{ fontSize: '0.82rem', color: 'var(--text-muted)', padding: '8px 2px' }}>
                  No paired PS4 / Wireless Controllers found in Windows Bluetooth cache. Put a PS4 controller in pairing mode
                  (hold <strong>SHARE + PS</strong> until it double-flashes) and click <strong>1-Click Repair & Pair PS4</strong>.
                </div>
              ) : (
                bluetoothDevices
                  .filter((d) => d.isDs4Candidate)
                  .map((dev) => (
                    <div key={dev.address} className={`bt-row ${dev.isStaleZombie ? 'zombie' : ''}`}>
                      <div>
                        <div className="bt-name" style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                          {dev.name}
                          {dev.isConnected ? (
                            <span className="pill ok" style={{ padding: '2px 8px', fontSize: '0.7rem' }}>
                              Connected
                            </span>
                          ) : (
                            <span className="pill warn" style={{ padding: '2px 8px', fontSize: '0.7rem' }}>
                              Stale / Disconnected
                            </span>
                          )}
                        </div>
                        <div className="bt-mac">MAC: {dev.address}</div>
                      </div>
                      <div style={{ display: 'flex', gap: 6 }}>
                        {dev.isConnected && (
                          <button
                            className="btn btn-sm"
                            title="Cleanly power off HID link to prevent ghost state"
                            onClick={() => postJson('/api/bluetooth/disconnect', { address: dev.address })}
                          >
                            <Power size={13} /> Clean Off
                          </button>
                        )}
                        <button
                          className="btn btn-sm btn-danger"
                          title="Forget broken Windows Bluetooth pairing"
                          onClick={() => postJson('/api/bluetooth/forget', { address: dev.address })}
                        >
                          <Trash2 size={13} /> Forget
                        </button>
                      </div>
                    </div>
                  ))
              )}
            </div>
          </section>

          {/* Activity Log */}
          <section className="panel">
            <div className="panel-header" style={{ marginBottom: 10 }}>
              <div className="panel-title">Live Hub Activity</div>
              <span className="panel-subtitle">Real-time HID, Bluetooth & ViGEmBus events</span>
            </div>
            <div className="log-box">
              {recentLogs.map((entry, idx) => (
                <div key={idx} className="log-line">
                  <span className="log-time">{new Date(entry.timestamp).toLocaleTimeString()}</span>
                  <span className="log-cat">[{entry.category}]</span>
                  <span className={`log-${entry.level}`}>{entry.message}</span>
                </div>
              ))}
            </div>
          </section>
        </div>

        {/* RIGHT COLUMN: Mobile QR Join & Security Controls */}
        <aside>
          <section className="panel qr-card">
            <div className="panel-title">
              <QrCode size={18} color="#00e065" />
              Instant Mobile Gamepad Join
            </div>
            <p className="panel-subtitle">
              Zero app install! Scan on Android or iOS (same Wi-Fi) for a fullscreen PS4/Xbox touch gamepad.
            </p>

            <div className="qr-box">
              {system.qrVersion ? (
                <img
                  src={`/api/qr.svg?v=${system.qrVersion}`}
                  alt="Scan to open IridisPad Mobile Gamepad"
                />
              ) : (
                <span>Generating QR...</span>
              )}
            </div>

            {system.pinRequired && (
              <div className="pin-display" title="6-digit local Wi-Fi security PIN">
                <ShieldCheck size={18} color="#4ade80" />
                <span>{system.sessionPin}</span>
              </div>
            )}

            <div className="url-box">{system.padUrl}</div>

            <div className="auto-slot-callout">
              <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontWeight: 700, marginBottom: 4 }}>
                <CheckCircle2 size={14} color="#4ade80" />
                Auto-Slot Detection Active
              </div>
              {system.physicalCount > 0 ? (
                <span>
                  Detected <strong>{system.physicalCount} physical controller{system.physicalCount > 1 ? 's' : ''}</strong>.
                  Next phone automatically spawns as{' '}
                  <strong style={{ color: nextAutoColor.hex }}>
                    Player {nextAutoSlot} ({nextAutoColor.name})
                  </strong>{' '}
                  — zero manual layout setup!
                </span>
              ) : (
                <span>
                  Next phone will automatically join as{' '}
                  <strong style={{ color: nextAutoColor.hex }}>
                    Player {nextAutoSlot} ({nextAutoColor.name})
                  </strong>
                  .
                </span>
              )}
            </div>

            <div style={{ display: 'flex', gap: 8, width: '100%' }}>
              <a
                className="btn btn-primary"
                style={{ flex: 1 }}
                href={system.padUrl}
                target="_blank"
                rel="noreferrer"
              >
                <Smartphone size={14} /> Test Pad Locally
              </a>
              <button className="btn" onClick={() => postJson('/api/settings/rotate-pin')}>
                <RefreshCw size={14} /> New PIN
              </button>
            </div>

            {!system.adbInstalled ? (
              <button
                className="btn btn-primary"
                style={{ width: '100%' }}
                disabled={usbBusy}
                onClick={async () => {
                  setUsbBusy(true);
                  setUsbMessage('Downloading official Google ADB (~6 MB) from dl.google.com...');
                  try {
                    const r = await postJson('/api/usb/adb-download');
                    setUsbMessage(r.message || 'Done.');
                  } finally {
                    setUsbBusy(false);
                  }
                }}
              >
                <Usb size={14} /> {usbBusy ? 'Downloading Official ADB...' : '1-Click Download Official ADB (~1ms USB Mode)'}
              </button>
            ) : (
              <button
                className="btn"
                style={{ width: '100%' }}
                disabled={usbBusy}
                onClick={async () => {
                  setUsbBusy(true);
                  setUsbMessage('Activating ~1ms USB tunnel via ADB...');
                  try {
                    const r = await postJson('/api/usb/adb-reverse');
                    setUsbMessage(r.message || 'Done.');
                  } finally {
                    setUsbBusy(false);
                  }
                }}
              >
                <Usb size={14} color="#4ade80" /> Enable ~1ms Wired USB Phone Mode (ADB Ready)
              </button>
            )}
            {usbMessage && (
              <div style={{ fontSize: '0.74rem', color: '#93c5fd', textAlign: 'left', width: '100%' }}>
                {usbMessage}
              </div>
            )}
          </section>

          {/* Hub Settings */}
          <section className="panel">
            <div className="panel-title" style={{ marginBottom: 10 }}>
              <ShieldCheck size={17} color="#60a5fa" />
              Hub & Security Controls
            </div>

            <div className="toggle-row">
              <span>Auto Game Mode when FC 26 Runs</span>
              <input
                type="checkbox"
                checked={system.autoGameModeOnLaunch}
                onChange={(e) => postJson('/api/settings/auto-gamemode', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>Zero-Lag Game Mode (Freeze HID/BT)</span>
              <input
                type="checkbox"
                checked={system.gameModeEnabled}
                onChange={(e) => postJson('/api/settings/game-mode', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span title="DS4Windows-style pure 1-way Bluetooth: skips all outbound BT 0x11 lightbar/rumble writes for lowest wireless latency">
                Zero-Output Pure BT Mode (No BT LEDs)
              </span>
              <input
                type="checkbox"
                checked={system.zeroOutputBtMode}
                onChange={(e) => postJson('/api/settings/zero-output-bt', { enabled: e.target.checked })}
              />
            </div>

            {system.highResTimerActive && (
              <div className="toggle-row" style={{ fontSize: '0.76rem', color: '#4ade80' }}>
                <span>Windows 1ms High-Precision Timer</span>
                <strong>ACTIVE (1.0ms)</strong>
              </div>
            )}

            <div className="toggle-row" style={{ flexDirection: 'column', alignItems: 'stretch', gap: 6 }}>
              <div style={{ display: 'flex', justifyContent: 'space-between' }}>
                <span>FC 26 Pre-Plugged Virtual Slots</span>
                <strong style={{ color: '#60a5fa' }}>{system.prePluggedMobileSlots} Reserved</strong>
              </div>
              <div style={{ display: 'flex', gap: 6 }}>
                {[0, 1, 2, 3, 4].map((n) => (
                  <button
                    key={n}
                    className={`btn btn-sm ${system.prePluggedMobileSlots === n ? 'btn-primary' : ''}`}
                    style={{ flex: 1 }}
                    onClick={() => postJson('/api/settings/preplug-slots', { count: n })}
                  >
                    {n}
                  </button>
                ))}
              </div>
              <span style={{ fontSize: '0.7rem', color: 'var(--text-muted)' }}>
                Set BEFORE launching EA FC 26 so the game detects mobile pads at boot &amp; phone reconnects never drop slots. Set 0 for pure 4× PS4!
              </span>
            </div>

            <div className="toggle-row" style={{ flexDirection: 'column', alignItems: 'stretch', gap: 6 }}>
              <div style={{ display: 'flex', justifyContent: 'space-between' }}>
                <span>PS4 BT Anti-Lag Poll Rate</span>
                <strong style={{ color: '#4ade80' }}>
                  {system.effectiveBtPollMs}ms ({Math.round(1000 / Math.max(1, system.effectiveBtPollMs))}Hz)
                </strong>
              </div>
              <div style={{ display: 'flex', gap: 6 }}>
                {[
                  { v: 0, label: 'Auto (Anti-Lag)' },
                  { v: 4, label: '4ms (250Hz)' },
                  { v: 8, label: '8ms (125Hz)' },
                ].map((opt) => (
                  <button
                    key={opt.v}
                    className={`btn btn-sm ${system.btPollIntervalMs === opt.v ? 'btn-primary' : ''}`}
                    style={{ flex: 1, fontSize: '0.7rem' }}
                    onClick={() => postJson('/api/settings/bt-poll-rate', { count: opt.v })}
                  >
                    {opt.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="toggle-row">
              <span>Audio Chimes (Pair &amp; Low Battery)</span>
              <input
                type="checkbox"
                checked={system.audioChimesEnabled}
                onChange={(e) => postJson('/api/settings/audio-chimes', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span title="Useful alerts only: PS4 auto-pair ready, low battery (<=15%), phone join/drop, and BT congestion">
                Windows Notifications (Useful Alerts Only)
              </span>
              <input
                type="checkbox"
                checked={system.windowsNotificationsEnabled}
                onChange={(e) => postJson('/api/settings/notifications', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>Auto-Sync PS4 Lightbar Colors</span>
              <input
                type="checkbox"
                checked={system.autoLightbarSyncEnabled}
                onChange={(e) => postJson('/api/settings/lightbar-sync', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>Require 6-Digit PIN on Wi-Fi</span>
              <input
                type="checkbox"
                checked={system.pinRequired}
                onChange={(e) => postJson('/api/settings/pin-required', { enabled: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>Lock Slots (Block New Phones)</span>
              <button
                className={`btn btn-sm ${system.slotsLocked ? 'btn-danger' : ''}`}
                onClick={() => postJson('/api/settings/lock-slots', { enabled: !system.slotsLocked })}
              >
                {system.slotsLocked ? (
                  <>
                    <Lock size={13} /> Locked
                  </>
                ) : (
                  <>
                    <Unlock size={13} /> Open
                  </>
                )}
              </button>
            </div>
          </section>

          {/* Quick Tips */}
          <section className="panel" style={{ fontSize: '0.78rem', color: 'var(--text-muted)' }}>
            <div className="panel-title" style={{ marginBottom: 8, fontSize: '0.88rem' }}>
              Couch Gaming Pro-Tips
            </div>
            <ul style={{ paddingLeft: 18, display: 'flex', flexDirection: 'column', gap: 6 }}>
              <li>
                <strong>Can&apos;t connect from phone?</strong> Run{' '}
                <code>Fix-Bluetooth-Power.ps1</code> as Admin once to open Windows Firewall port{' '}
                <strong>{system.port}</strong> (Private Wi-Fi) and disable Bluetooth power-saving.
              </li>
              <li>
                <strong>EA FC 26 AntiCheat:</strong> Keep DS4Windows & HidHide closed. PadSync uses native PS4 HID
                pass-through + ViGEmBus for mobile controllers only.
              </li>
              <li>
                <strong>1ms Wired Phone Mode:</strong> Plug Android in via USB and run{' '}
                <code>adb reverse tcp:{system.port} tcp:{system.port}</code>, then open{' '}
                <code>http://localhost:{system.port}/pad.html</code>.
              </li>
            </ul>
          </section>
        </aside>
      </div>
    </div>
  );
}

function SlotCard({
  slot,
  isSwapSource,
  isSwapActive,
  onSwapClick,
}: {
  slot: ControllerSlotDto;
  isSwapSource: boolean;
  isSwapActive: boolean;
  onSwapClick: () => void;
}) {
  const effectiveColor = slot.gameColorHex || slot.colorHex;

  return (
    <div
      className="slot-card"
      style={{
        borderColor: isSwapSource ? '#fff' : undefined,
        boxShadow: isSwapSource ? `0 0 0 2px ${effectiveColor}` : undefined,
      }}
    >
      <div
        className="slot-lightbar"
        style={{
          backgroundColor: effectiveColor,
          boxShadow: `0 0 18px ${effectiveColor}`,
        }}
      />

      <div className="slot-top">
        <div
          className="slot-badge"
          style={{
            backgroundColor: effectiveColor,
            boxShadow: `0 0 14px ${effectiveColor}66`,
          }}
        >
          P{slot.slotNumber}
        </div>

        <div className="slot-info">
          <div className="slot-name" title={slot.name}>
            {slot.name}
          </div>
          <div className="slot-meta">
            {slot.kind === 'PhysicalDs4' && (
              <>
                {slot.transport === 'Bluetooth' ? <Bluetooth size={12} /> : <Usb size={12} />}
                <span>
                  {slot.isDualSense
                    ? (slot.transport === 'Bluetooth' ? 'PS5 DualSense BT' : 'PS5 DualSense USB')
                    : (slot.transport === 'Bluetooth' ? 'PS4 Bluetooth' : 'PS4 USB')}
                </span>
                {slot.bluetoothAddress && (
                  <span style={{ color: '#94a3b8', fontFamily: 'monospace', fontSize: '0.72rem' }}>
                    • {slot.bluetoothAddress.slice(-5)}
                  </span>
                )}
                {slot.isClone && <span style={{ color: '#fbbf24' }}>• 3rd-Party</span>}
              </>
            )}
            {slot.kind === 'PhysicalXInput' && (
              <>
                <Gamepad2 size={12} />
                <span>Physical XInput</span>
              </>
            )}
            {slot.kind === 'MobileVirtual' && (
              <>
                <Wifi size={12} color="#4ade80" />
                <span>Mobile ({slot.virtualTarget})</span>
                {slot.usesWebRtcUdp && <span style={{ color: '#38bdf8', fontWeight: 700 }}>• UDP</span>}
                {slot.pingMs !== null && <span style={{ color: '#4ade80' }}>• {slot.pingMs} ms</span>}
                {slot.inputHz !== null && slot.inputHz > 0 && (
                  <span style={{ color: '#60a5fa' }}>• {slot.inputHz} Hz</span>
                )}
              </>
            )}

            {slot.batteryPercent !== null && (
              <span style={{ display: 'inline-flex', alignItems: 'center', gap: 3 }}>
                {slot.isCharging ? <BatteryCharging size={12} color="#4ade80" /> : <Battery size={12} />}
                {slot.batteryPercent}%
              </span>
            )}
          </div>
        </div>
      </div>

      {/* Live Latency & Jitter Sparkline for Mobile Controllers */}
      {slot.kind === 'MobileVirtual' && (
        <LatencySparkline
          history={slot.pingHistory ?? []}
          pingMs={slot.pingMs}
          jitterMs={slot.jitterMs}
          dropped={slot.droppedPackets ?? 0}
          color={effectiveColor}
        />
      )}

      {/* Lightbar Color Swatches */}
      <div className="swatch-row">
        {PS4_SWATCHES.slice(0, 6).map((sw) => (
          <button
            key={sw.hex}
            className={`swatch ${slot.colorHex.toUpperCase() === sw.hex.toUpperCase() ? 'selected' : ''}`}
            style={{ backgroundColor: sw.hex }}
            title={sw.name}
            onClick={() => postJson(`/api/slots/${slot.id}/color`, { colorHex: sw.hex })}
          />
        ))}
        <input
          type="color"
          className="color-picker-input"
          value={slot.colorHex}
          title="Manual Override RGB Lightbar Color"
          onChange={(e) => postJson(`/api/slots/${slot.id}/color`, { colorHex: e.target.value })}
        />
        {slot.isManualColor ? (
          <button
            className="btn btn-sm"
            style={{ padding: '2px 8px', fontSize: '0.68rem' }}
            title="Clear manual override and return to automatic slot color"
            onClick={() => postJson(`/api/slots/${slot.id}/color/auto`)}
          >
            Manual ✕ Auto
          </button>
        ) : (
          <span style={{ fontSize: '0.7rem', color: '#4ade80', fontWeight: 600 }}>Auto</span>
        )}
        {slot.gameColorHex && (
          <span style={{ fontSize: '0.7rem', color: '#93c5fd' }}>Game LED Live</span>
        )}
      </div>

      {/* Actions */}
      <div className="slot-actions">
        <button
          className="btn btn-sm"
          title="Flash white & rumble to identify this controller"
          onClick={() => postJson(`/api/slots/${slot.id}/identify`)}
        >
          <Zap size={12} /> Identify
        </button>

        <button
          className={`btn btn-sm ${isSwapSource ? 'btn-primary' : ''}`}
          onClick={onSwapClick}
        >
          <ArrowUpDown size={12} />
          {isSwapSource ? 'Pick Target...' : isSwapActive ? 'Swap Here' : 'Swap Slot'}
        </button>

        {slot.kind === 'MobileVirtual' && (
          <>
            <button
              className="btn btn-sm"
              title="Toggle between Xbox 360 (FC26/Universal) and DualShock 4 (Live Game LED)"
              onClick={() => {
                const next: VirtualTargetMode =
                  slot.virtualTarget === 'Xbox360' ? 'DualShock4' : 'Xbox360';
                postJson(`/api/slots/${slot.id}/mode`, { mode: next });
              }}
            >
              {slot.virtualTarget === 'Xbox360' ? 'Switch to DS4' : 'Switch to X360'}
            </button>
            <button
              className="btn btn-sm btn-danger"
              onClick={() => postJson(`/api/slots/${slot.id}/kick`)}
            >
              Kick
            </button>
          </>
        )}

        {slot.kind === 'PhysicalDs4' && slot.transport === 'Bluetooth' && (
          <>
            <button
              className="btn btn-sm btn-danger"
              title="Power off this wireless PS4 controller immediately (without unpairing or holding the PS button)"
              onClick={() => postJson(`/api/slots/${slot.id}/power-off`)}
            >
              <Power size={12} /> Power Off
            </button>
            <button
              className="btn btn-sm"
              title="Toggle Bluetooth Clone Compatibility framing if lightbar doesn't update on a 3rd-party DS4"
              onClick={() =>
                postJson(`/api/slots/${slot.id}/clone-compat`, { enabled: !slot.cloneCompatMode })
              }
            >
              {slot.cloneCompatMode ? 'Clone Mode: ON' : 'Clone Mode: OFF'}
            </button>
          </>
        )}
      </div>
    </div>
  );
}

function LatencySparkline({
  history,
  pingMs,
  jitterMs,
  dropped,
  color,
}: {
  history: number[];
  pingMs: number | null;
  jitterMs: number | null;
  dropped: number;
  color: string;
}) {
  const pts = history.length >= 2 ? history : [pingMs ?? 2, pingMs ?? 2];
  const maxVal = Math.max(12, ...pts);
  const w = 220;
  const h = 32;
  const coords = pts
    .map((v, i) => {
      const x = (i / Math.max(1, pts.length - 1)) * w;
      const y = h - Math.min(1, v / maxVal) * (h - 6) - 3;
      return `${x.toFixed(1)},${y.toFixed(1)}`;
    })
    .join(' ');

  return (
    <div
      style={{
        background: 'rgba(5, 8, 16, 0.72)',
        border: '1px solid rgba(148, 163, 184, 0.15)',
        borderRadius: 9,
        padding: '6px 9px',
        marginBottom: 8,
      }}
    >
      <div style={{ display: 'flex', justifyContent: 'space-between', fontSize: '0.68rem', color: '#94a3b8', marginBottom: 4 }}>
        <span>
          Ping <strong style={{ color: '#4ade80' }}>{pingMs ?? '--'}ms</strong> • Jitter{' '}
          <strong style={{ color: (jitterMs ?? 0) > 5 ? '#fbbf24' : '#38bdf8' }}>
            {jitterMs !== null ? `${jitterMs}ms` : '--'}
          </strong>
        </span>
        <span>
          Dropped:{' '}
          <strong style={{ color: dropped > 0 ? '#fb7185' : '#94a3b8' }}>{dropped}</strong>
        </span>
      </div>
      <svg viewBox={`0 0 ${w} ${h}`} style={{ width: '100%', height: 28, display: 'block' }}>
        <polyline
          fill="none"
          stroke={color}
          strokeWidth="2"
          strokeLinecap="round"
          strokeLinejoin="round"
          points={coords}
        />
      </svg>
    </div>
  );
}
