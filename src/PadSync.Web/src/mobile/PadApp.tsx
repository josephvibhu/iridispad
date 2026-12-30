import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Gamepad2, Maximize, Settings, Shield, Wifi, X, Zap } from 'lucide-react';
import { PAD_BUTTON } from '../shared/types';
import { HapticStrength, MobileHapticEngine } from './haptics';

type SkinMode = 'ps4' | 'xbox';

interface AnalogState {
  lx: number;
  ly: number;
  rx: number;
  ry: number;
}

// 125Hz peak analog dispatch (8ms throttle, bypassing 60Hz rAF latency!)
const ANALOG_MIN_SEND_INTERVAL_MS = 8;

function rgbToHex(r: number, g: number, b: number) {
  return (
    '#' +
    [r, g, b]
      .map((v) => v.toString(16).padStart(2, '0'))
      .join('')
      .toUpperCase()
  );
}

function isRunningInstalledApp(): boolean {
  return (
    window.matchMedia('(display-mode: fullscreen)').matches ||
    window.matchMedia('(display-mode: standalone)').matches ||
    (window.navigator as any).standalone === true
  );
}

function isIosDevice(): boolean {
  if (typeof navigator === 'undefined') return false;
  return (
    /iPad|iPhone|iPod/.test(navigator.userAgent) ||
    (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1)
  );
}

export default function PadApp() {
  const params = new URLSearchParams(window.location.search);
  const urlPin = params.get('pin');
  const savedPin = localStorage.getItem('padsync_pin') ?? '';
  const initialPin = urlPin ?? savedPin;

  const [pin, setPin] = useState(initialPin);
  const [deviceName, setDeviceName] = useState(
    localStorage.getItem('padsync_name') ?? 'Phone Pad'
  );
  const [skin, setSkin] = useState<SkinMode>(
    (localStorage.getItem('padsync_skin') as SkinMode) || 'xbox'
  );
  const [scale, setScale] = useState<number>(
    Number(localStorage.getItem('padsync_scale') || '1')
  );
  const [deadzone, setDeadzone] = useState<number>(
    Number(localStorage.getItem('padsync_deadzone') || '0.06')
  );
  const [floatingStick, setFloatingStick] = useState<boolean>(
    localStorage.getItem('padsync_float') !== '0'
  );
  const [precisionCurve, setPrecisionCurve] = useState<boolean>(
    localStorage.getItem('padsync_curve') !== '0'
  );
  const [showDpad, setShowDpad] = useState<boolean>(
    localStorage.getItem('padsync_dpad') === '1'
  );
  const [touchHaptics, setTouchHaptics] = useState<boolean>(
    localStorage.getItem('padsync_haptics') !== '0'
  );
  const [rimTickHaptics, setRimTickHaptics] = useState<boolean>(
    localStorage.getItem('padsync_rimtick') !== '0'
  );
  const [gameRumble, setGameRumble] = useState<boolean>(
    localStorage.getItem('padsync_rumble') !== '0'
  );
  const [hapticStrength, setHapticStrength] = useState<HapticStrength>(
    (localStorage.getItem('padsync_haptic_str') as HapticStrength) || 'strong'
  );

  const [connected, setConnected] = useState(false);
  const [connecting, setConnecting] = useState(false);
  const [reconnecting, setReconnecting] = useState(false);
  const [udpActive, setUdpActive] = useState(false);
  const [connectError, setConnectError] = useState<string | null>(null);
  const [showSettings, setShowSettings] = useState(false);

  const [isFullscreen, setIsFullscreen] = useState<boolean>(
    () => Boolean(document.fullscreenElement) || isRunningInstalledApp() || isIosDevice()
  );
  const [shareFeedback, setShareFeedback] = useState<string | null>(null);
  const [dismissedFsOverlay, setDismissedFsOverlay] = useState<boolean>(false);
  const [installPromptEvent, setInstallPromptEvent] = useState<any>(null);

  // Live synced state from PC Hub
  const [slotNumber, setSlotNumber] = useState(1);
  const [lightbarHex, setLightbarHex] = useState('#0044FF');
  const [lightbarRgb, setLightbarRgb] = useState<[number, number, number]>([0, 68, 255]);
  const [isGameLed, setIsGameLed] = useState(false);
  const [targetLabel, setTargetLabel] = useState<'X360' | 'DS4'>('X360');
  const [flashActive, setFlashActive] = useState(false);
  const [pingMs, setPingMs] = useState<number | null>(null);

  const [pressedMask, setPressedMask] = useState(0);
  const [ltPressed, setLtPressed] = useState(false);
  const [rtPressed, setRtPressed] = useState(false);

  // Zero-React-Render direct DOM refs for analog sticks (0 React re-renders during drag!)
  const leftZoneRef = useRef<HTMLDivElement | null>(null);
  const leftKnobRef = useRef<HTMLDivElement | null>(null);
  const rightZoneRef = useRef<HTMLDivElement | null>(null);
  const rightKnobRef = useRef<HTMLDivElement | null>(null);

  // Network & zero-allocation packet refs (WebSocket + WebRTC Unordered UDP DataChannel)
  const wsRef = useRef<WebSocket | null>(null);
  const rtcPcRef = useRef<RTCPeerConnection | null>(null);
  const rtcDcRef = useRef<RTCDataChannel | null>(null);
  const padRootRef = useRef<HTMLDivElement | null>(null);
  const userDisconnectedRef = useRef(false);
  const reconnectTimerRef = useRef<number | null>(null);
  const lastPinRef = useRef(initialPin);
  const lastNameRef = useRef(deviceName);
  const lastSkinRef = useRef<SkinMode>(skin);

  const buttonsRef = useRef<number>(0);
  const ltRef = useRef<number>(0);
  const rtRef = useRef<number>(0);
  const axesRef = useRef<AnalogState>({ lx: 0, ly: 0, rx: 0, ry: 0 });
  const seqRef = useRef<number>(0);
  const lastSendMsRef = useRef<number>(0);
  const pendingTimerRef = useRef<number | null>(null);
  const packetBufRef = useRef<ArrayBuffer>(new ArrayBuffer(16));
  const packetViewRef = useRef<DataView>(new DataView(packetBufRef.current));
  const pingBufRef = useRef<ArrayBuffer>(new ArrayBuffer(11));
  const pingViewRef = useRef<DataView>(new DataView(pingBufRef.current));
  const lastFrameKeyRef = useRef<string>('');
  const pingMsRef = useRef<number>(0);

  const deadzoneRef = useRef(deadzone);
  const floatingStickRef = useRef(floatingStick);
  const precisionCurveRef = useRef(precisionCurve);
  const hapticsRef = useRef<MobileHapticEngine>(new MobileHapticEngine());
  const wakeLockRef = useRef<any>(null);

  const facePointersRef = useRef<Map<number, number>>(new Map());
  const dpadPointersRef = useRef<Map<number, number>>(new Map());

  useEffect(() => {
    deadzoneRef.current = deadzone;
    localStorage.setItem('padsync_deadzone', String(deadzone));
  }, [deadzone]);

  useEffect(() => {
    floatingStickRef.current = floatingStick;
    localStorage.setItem('padsync_float', floatingStick ? '1' : '0');
  }, [floatingStick]);

  useEffect(() => {
    precisionCurveRef.current = precisionCurve;
    localStorage.setItem('padsync_curve', precisionCurve ? '1' : '0');
  }, [precisionCurve]);

  useEffect(() => {
    localStorage.setItem('padsync_dpad', showDpad ? '1' : '0');
  }, [showDpad]);

  useEffect(() => {
    hapticsRef.current.touchEnabled = touchHaptics;
    localStorage.setItem('padsync_haptics', touchHaptics ? '1' : '0');
  }, [touchHaptics]);

  useEffect(() => {
    hapticsRef.current.rimTickEnabled = rimTickHaptics;
    localStorage.setItem('padsync_rimtick', rimTickHaptics ? '1' : '0');
  }, [rimTickHaptics]);

  useEffect(() => {
    hapticsRef.current.gameRumbleEnabled = gameRumble;
    localStorage.setItem('padsync_rumble', gameRumble ? '1' : '0');
  }, [gameRumble]);

  useEffect(() => {
    hapticsRef.current.strength = hapticStrength;
    localStorage.setItem('padsync_haptic_str', hapticStrength);
  }, [hapticStrength]);

  useEffect(() => {
    lastSkinRef.current = skin;
    localStorage.setItem('padsync_skin', skin);
  }, [skin]);

  useEffect(() => {
    localStorage.setItem('padsync_scale', String(scale));
  }, [scale]);

  useEffect(() => {
    const onFsChange = () => {
      const fs =
        Boolean(document.fullscreenElement || (document as any).webkitFullscreenElement) ||
        isRunningInstalledApp();
      setIsFullscreen(fs);
    };
    const onBeforeInstall = (e: Event) => {
      e.preventDefault();
      setInstallPromptEvent(e);
    };

    document.addEventListener('fullscreenchange', onFsChange);
    document.addEventListener('webkitfullscreenchange', onFsChange);
    window.addEventListener('beforeinstallprompt', onBeforeInstall);
    return () => {
      document.removeEventListener('fullscreenchange', onFsChange);
      document.removeEventListener('webkitfullscreenchange', onFsChange);
      window.removeEventListener('beforeinstallprompt', onBeforeInstall);
    };
  }, []);

  useEffect(() => {
    if (!connected) return;
    const el = padRootRef.current;
    if (!el) return;

    const blockDefault = (e: Event) => e.preventDefault();
    el.addEventListener('touchmove', blockDefault, { passive: false });
    el.addEventListener('contextmenu', blockDefault);
    return () => {
      el.removeEventListener('touchmove', blockDefault);
      el.removeEventListener('contextmenu', blockDefault);
    };
  }, [connected]);

  // Send 16-byte binary packet over WebRTC UDP DataChannel (if open) OR WebSocket fallback!
  const sendBinaryPayload = useCallback((buf: ArrayBuffer) => {
    const dc = rtcDcRef.current;
    if (dc && dc.readyState === 'open') {
      try {
        dc.send(buf);
        return;
      } catch {
        // fallback to WS below
      }
    }
    const ws = wsRef.current;
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(buf);
    }
  }, []);

  const sendInputNow = useCallback(
    (force = false) => {
      if (pendingTimerRef.current !== null) {
        clearTimeout(pendingTimerRef.current);
        pendingTimerRef.current = null;
      }

      const btns = buttonsRef.current & 0xffff;
      const lx = Math.round(axesRef.current.lx * 32767);
      const ly = Math.round(axesRef.current.ly * 32767);
      const rx = Math.round(axesRef.current.rx * 32767);
      const ry = Math.round(axesRef.current.ry * 32767);
      const lt = ltRef.current;
      const rt = rtRef.current;

      // Idle frame deduplication: skip redundant identical frames (saves Wi-Fi wakeups & battery!)
      const frameKey = `${btns}|${lx}|${ly}|${rx}|${ry}|${lt}|${rt}`;
      if (!force && frameKey === lastFrameKeyRef.current) {
        return;
      }
      lastFrameKeyRef.current = frameKey;

      const view = packetViewRef.current;
      view.setUint8(0, 0x01);
      view.setUint16(1, btns, true);
      view.setInt16(3, lx, true);
      view.setInt16(5, ly, true);
      view.setInt16(7, rx, true);
      view.setInt16(9, ry, true);
      view.setUint8(11, lt);
      view.setUint8(12, rt);
      view.setUint8(13, 0);
      seqRef.current = (seqRef.current + 1) & 0xffff;
      if (seqRef.current === 0) seqRef.current = 1; // reserve 0 for neutral reset
      view.setUint16(14, seqRef.current, true);

      sendBinaryPayload(packetBufRef.current);
      lastSendMsRef.current = performance.now();
    },
    [sendBinaryPayload]
  );

  const sendAnalogThrottled = useCallback(() => {
    const now = performance.now();
    const elapsed = now - lastSendMsRef.current;
    if (elapsed >= ANALOG_MIN_SEND_INTERVAL_MS) {
      sendInputNow();
    } else if (pendingTimerRef.current === null) {
      pendingTimerRef.current = window.setTimeout(() => {
        pendingTimerRef.current = null;
        sendInputNow();
      }, ANALOG_MIN_SEND_INTERVAL_MS - elapsed);
    }
  }, [sendInputNow]);

  const closeWebRtc = useCallback(() => {
    try { rtcDcRef.current?.close(); } catch {}
    try { rtcPcRef.current?.close(); } catch {}
    rtcDcRef.current = null;
    rtcPcRef.current = null;
    setUdpActive(false);
  }, []);

  // Shared binary handler for BOTH WebRTC UDP DataChannel and WebSocket (rumble + lightbar + pong!)
  const handleServerBinaryMessage = useCallback((buf: ArrayBuffer) => {
    const view = new DataView(buf);
    if (view.byteLength < 1) return;
    const type = view.getUint8(0);

    if (type === 0x10 && view.byteLength >= 10) {
      const slot = view.getUint8(1);
      const r = view.getUint8(2);
      const g = view.getUint8(3);
      const b = view.getUint8(4);
      const smallM = view.getUint8(5);
      const largeM = view.getUint8(6);
      const flashOn = view.getUint8(7);
      const modeFlags = view.getUint8(9);

      setSlotNumber(slot);
      setLightbarRgb([r, g, b]);
      setLightbarHex(rgbToHex(r, g, b));
      setIsGameLed((modeFlags & 1) !== 0);
      setTargetLabel((modeFlags & 2) !== 0 ? 'DS4' : 'X360');
      setFlashActive(flashOn > 0);
      hapticsRef.current.setGameMotors(smallM, largeM);
    } else if (type === 0x11 && view.byteLength >= 9) {
      const sentAt = view.getFloat64(1, true);
      const rtt = Math.max(1, Math.round(performance.now() - sentAt));
      pingMsRef.current = rtt;
      setPingMs(rtt);
    }
  }, []);

  // Automatically upgrade LAN connection to Unordered/Unreliable WebRTC UDP DataChannel!
  const upgradeToWebRtcUdp = useCallback(
    async (sessionId: string, usePin: string) => {
      if (typeof RTCPeerConnection === 'undefined') return;
      closeWebRtc();

      try {
        const pc = new RTCPeerConnection({ iceServers: [] });
        rtcPcRef.current = pc;

        // Unordered + 0 retransmits = true UDP latest-is-best gamepad streaming!
        const dc = pc.createDataChannel('pad', {
          ordered: false,
          maxRetransmits: 0,
        });
        dc.binaryType = 'arraybuffer';
        rtcDcRef.current = dc;

        dc.onopen = () => setUdpActive(true);
        dc.onclose = () => setUdpActive(false);
        dc.onerror = () => setUdpActive(false);
        dc.onmessage = (ev) => {
          if (ev.data instanceof ArrayBuffer) {
            handleServerBinaryMessage(ev.data);
          }
        };

        const offer = await pc.createOffer();
        await pc.setLocalDescription(offer);

        // Wait briefly (~900ms max) for LAN host ICE candidates to complete
        await new Promise<void>((resolve) => {
          if (pc.iceGatheringState === 'complete') return resolve();
          const timer = window.setTimeout(resolve, 900);
          pc.onicegatheringstatechange = () => {
            if (pc.iceGatheringState === 'complete') {
              clearTimeout(timer);
              resolve();
            }
          };
        });

        const localSdp = pc.localDescription?.sdp;
        if (!localSdp) return;

        const res = await fetch(
          `/api/webrtc/offer/${encodeURIComponent(sessionId)}?pin=${encodeURIComponent(usePin.trim())}`,
          {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ sdp: localSdp }),
          }
        );

        if (!res.ok) {
          closeWebRtc();
          return;
        }

        const answer = await res.json();
        if (answer?.sdp) {
          await pc.setRemoteDescription({ type: 'answer', sdp: answer.sdp });
        }
      } catch {
        // Silently stay on low-latency TCP_NODELAY WebSocket fallback!
        closeWebRtc();
      }
    },
    [closeWebRtc, handleServerBinaryMessage]
  );

  // Attach native pointerrawupdate + pointermove handlers directly on stick zones (0 React re-renders!)
  useEffect(() => {
    if (!connected) return;

    const bindStickDom = (
      zoneEl: HTMLDivElement | null,
      knobEl: HTMLDivElement | null,
      which: 'left' | 'right'
    ) => {
      if (!zoneEl || !knobEl) return () => {};

      let activePointerId = -1;
      let cx = 0;
      let cy = 0;
      let maxR = 52;
      let sawRawUpdate = false;
      let hitOuterRim = false;

      const applyPoint = (clientX: number, clientY: number) => {
        const dx = clientX - cx;
        const dy = clientY - cy;
        const dist = Math.hypot(dx, dy);
        const clamped = Math.min(dist, maxR);
        const angle = Math.atan2(dy, dx);
        const kx = Math.cos(angle) * clamped;
        const ky = Math.sin(angle) * clamped;

        // Direct GPU transform — zero React virtual DOM re-renders!
        knobEl.style.transform = `translate3d(${kx.toFixed(1)}px, ${ky.toFixed(1)}px, 0)`;

        const mag = clamped / maxR;
        // Crisp rim tick when thumb hits outer gate (physical stick feel on glass!)
        if (mag >= 0.96 && !hitOuterRim) {
          hitOuterRim = true;
          hapticsRef.current.stickRimTick();
        } else if (mag < 0.82) {
          hitOuterRim = false;
        }
        const dz = deadzoneRef.current;
        let nx = 0;
        let ny = 0;

        if (mag > dz) {
          let scaled = (mag - dz) / (1 - dz);
          if (precisionCurveRef.current) {
            scaled = Math.pow(scaled, 1.32);
          }
          nx = Math.cos(angle) * scaled;
          ny = Math.sin(angle) * scaled;
        }

        if (which === 'left') {
          axesRef.current.lx = nx;
          axesRef.current.ly = ny;
        } else {
          axesRef.current.rx = nx;
          axesRef.current.ry = ny;
        }
        sendAnalogThrottled();
      };

      const resetStick = () => {
        activePointerId = -1;
        hitOuterRim = false;
        zoneEl.classList.remove('active');
        knobEl.style.transform = 'translate3d(0px, 0px, 0)';
        if (which === 'left') {
          axesRef.current.lx = 0;
          axesRef.current.ly = 0;
        } else {
          axesRef.current.rx = 0;
          axesRef.current.ry = 0;
        }
        sendInputNow();
      };

      const onDown = (e: PointerEvent) => {
        e.preventDefault();
        zoneEl.setPointerCapture(e.pointerId);
        const rect = zoneEl.getBoundingClientRect();
        activePointerId = e.pointerId;
        maxR = rect.width * 0.34;
        if (which === 'left' && floatingStickRef.current) {
          cx = e.clientX;
          cy = e.clientY;
        } else {
          cx = rect.left + rect.width / 2;
          cy = rect.top + rect.height / 2;
        }
        zoneEl.classList.add('active');
        applyPoint(e.clientX, e.clientY);
      };

      // Bypass 60Hz VSync frame throttling on Android Chrome using pointerrawupdate!
      const onRawMove = (e: Event) => {
        const pe = e as PointerEvent;
        if (pe.pointerId !== activePointerId) return;
        sawRawUpdate = true;
        applyPoint(pe.clientX, pe.clientY);
      };

      const onMove = (e: PointerEvent) => {
        if (e.pointerId !== activePointerId) return;
        e.preventDefault();
        if (sawRawUpdate) return; // Already handled with lower lag by pointerrawupdate!
        applyPoint(e.clientX, e.clientY);
      };

      const onUp = (e: PointerEvent) => {
        if (e.pointerId !== activePointerId) return;
        e.preventDefault();
        resetStick();
      };

      zoneEl.addEventListener('pointerdown', onDown, { passive: false });
      zoneEl.addEventListener('pointerrawupdate', onRawMove);
      zoneEl.addEventListener('pointermove', onMove, { passive: false });
      zoneEl.addEventListener('pointerup', onUp, { passive: false });
      zoneEl.addEventListener('pointercancel', onUp);

      return () => {
        zoneEl.removeEventListener('pointerdown', onDown);
        zoneEl.removeEventListener('pointerrawupdate', onRawMove);
        zoneEl.removeEventListener('pointermove', onMove);
        zoneEl.removeEventListener('pointerup', onUp);
        zoneEl.removeEventListener('pointercancel', onUp);
      };
    };

    const cleanupL = bindStickDom(leftZoneRef.current, leftKnobRef.current, 'left');
    const cleanupR = bindStickDom(rightZoneRef.current, rightKnobRef.current, 'right');
    return () => {
      cleanupL();
      cleanupR();
    };
  }, [connected, sendAnalogThrottled, sendInputNow]);

  const requestWakeLock = async () => {
    try {
      if ('wakeLock' in navigator) {
        wakeLockRef.current = await (navigator as any).wakeLock.request('screen');
      }
    } catch {}
  };

  const enterFullscreenLandscape = async () => {
    try {
      const docEl: any = document.documentElement;
      if (!document.fullscreenElement && !docEl.webkitFullscreenElement) {
        if (docEl.requestFullscreen) {
          await docEl.requestFullscreen({ navigationUI: 'hide' });
        } else if (docEl.webkitRequestFullscreen) {
          await docEl.webkitRequestFullscreen();
        }
      }
      setIsFullscreen(true);
      setDismissedFsOverlay(true);
    } catch {
      setDismissedFsOverlay(true);
    }

    try {
      const orient = (screen as any).orientation;
      if (orient && orient.lock) {
        await orient.lock('landscape').catch(() => {});
      }
    } catch {}

    requestWakeLock();
  };

  const connectToHub = useCallback(
    (usePin: string, useName: string, useSkin: SkinMode, isAutoRetry = false) => {
      if (reconnectTimerRef.current !== null) {
        clearTimeout(reconnectTimerRef.current);
        reconnectTimerRef.current = null;
      }
      closeWebRtc();
      if (wsRef.current) {
        wsRef.current.onclose = null;
        wsRef.current.close();
        wsRef.current = null;
      }

      userDisconnectedRef.current = false;
      lastPinRef.current = usePin;
      lastNameRef.current = useName;
      lastSkinRef.current = useSkin;

      if (!isAutoRetry) {
        setConnecting(true);
        setConnectError(null);
      }
      localStorage.setItem('padsync_pin', usePin);
      localStorage.setItem('padsync_name', useName);

      const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
      const qs = new URLSearchParams({
        pin: usePin.trim(),
        name: useName.trim() || 'Phone Pad',
        skin: useSkin,
      });

      const ws = new WebSocket(`${proto}//${location.host}/ws/pad?${qs.toString()}`);
      ws.binaryType = 'arraybuffer';
      wsRef.current = ws;

      ws.onopen = () => {
        setConnecting(false);
        setReconnecting(false);
        setConnected(true);
        setConnectError(null);
        requestWakeLock();
        sendInputNow(true);
      };

      ws.onmessage = (ev) => {
        // Handle initial session hello JSON to trigger automatic WebRTC UDP upgrade
        if (typeof ev.data === 'string') {
          try {
            const msg = JSON.parse(ev.data);
            if (msg?.type === 'hello' && msg?.sessionId) {
              upgradeToWebRtcUdp(msg.sessionId, usePin);
            }
          } catch {}
          return;
        }

        if (ev.data instanceof ArrayBuffer) {
          handleServerBinaryMessage(ev.data);
        }
      };

      ws.onclose = (ev) => {
        setConnecting(false);
        closeWebRtc();
        if (userDisconnectedRef.current || ev.code === 1000) {
          setConnected(false);
          setReconnecting(false);
          return;
        }
        if (ev.code === 1008) {
          setConnected(false);
          setReconnecting(false);
          setConnectError(ev.reason || 'Controller slots are full or locked on PC.');
          return;
        }
        setReconnecting(true);
        reconnectTimerRef.current = window.setTimeout(() => {
          connectToHub(lastPinRef.current, lastNameRef.current, lastSkinRef.current, true);
        }, 900);
      };

      ws.onerror = () => {
        setConnecting(false);
        if (!connected) {
          setConnectError('Connection refused. Check PIN and ensure phone is on same Wi-Fi as PC.');
        }
      };
    },
    [closeWebRtc, connected, handleServerBinaryMessage, sendInputNow, upgradeToWebRtcUdp]
  );

  useEffect(() => {
    if (urlPin || (isRunningInstalledApp() && savedPin.length === 6)) {
      connectToHub(urlPin || savedPin, deviceName, skin);
    }
    return () => {
      userDisconnectedRef.current = true;
      if (reconnectTimerRef.current !== null) clearTimeout(reconnectTimerRef.current);
      if (pendingTimerRef.current !== null) clearTimeout(pendingTimerRef.current);
      closeWebRtc();
      wsRef.current?.close(1000);
      hapticsRef.current.dispose();
      wakeLockRef.current?.release?.().catch?.(() => {});
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    const onVis = () => {
      if (document.visibilityState === 'visible') {
        if (connected) requestWakeLock();
        if (reconnecting && !userDisconnectedRef.current) {
          connectToHub(lastPinRef.current, lastNameRef.current, lastSkinRef.current, true);
        }
      }
    };
    document.addEventListener('visibilitychange', onVis);
    return () => document.removeEventListener('visibilitychange', onVis);
  }, [connected, reconnecting, connectToHub]);

  useEffect(() => {
    if (!connected) return;
    const pingInterval = window.setInterval(() => {
      // Reuse single 11-byte buffer (zero GC allocation per ping!)
      const dv = pingViewRef.current;
      dv.setUint8(0, 0x02);
      dv.setFloat64(1, performance.now(), true);
      dv.setUint16(9, Math.min(999, pingMsRef.current), true);
      sendBinaryPayload(pingBufRef.current);
    }, 1500);
    return () => clearInterval(pingInterval);
  }, [connected, sendBinaryPayload]);

  const syncClusterMask = useCallback(
    (clusterMask: number, pointerMap: Map<number, number>) => {
      let next = buttonsRef.current & ~clusterMask;
      for (const bits of pointerMap.values()) {
        next |= bits;
      }
      if (next !== buttonsRef.current) {
        const newlyPressed = next & ~buttonsRef.current;
        const newlyReleased = buttonsRef.current & ~next;
        buttonsRef.current = next;
        setPressedMask(next);
        if (newlyPressed) hapticsRef.current.faceDown();
        else if (newlyReleased) hapticsRef.current.faceUp();
        sendInputNow();
      }
    },
    [sendInputNow]
  );

  const FACE_MASK =
    PAD_BUTTON.NORTH | PAD_BUTTON.EAST | PAD_BUTTON.SOUTH | PAD_BUTTON.WEST;

  const resolveFaceBitAt = (el: Element, x: number, y: number): number => {
    const rect = el.getBoundingClientRect();
    const nx = (x - (rect.left + rect.width / 2)) / (rect.width / 2);
    const ny = (y - (rect.top + rect.height / 2)) / (rect.height / 2);
    if (Math.hypot(nx, ny) < 0.14) return 0;
    if (Math.abs(nx) > Math.abs(ny)) {
      return nx > 0 ? PAD_BUTTON.EAST : PAD_BUTTON.WEST;
    }
    return ny > 0 ? PAD_BUTTON.SOUTH : PAD_BUTTON.NORTH;
  };

  const faceClusterHandlers = {
    onPointerDown: (e: React.PointerEvent) => {
      e.preventDefault();
      e.currentTarget.setPointerCapture(e.pointerId);
      facePointersRef.current.set(
        e.pointerId,
        resolveFaceBitAt(e.currentTarget, e.clientX, e.clientY)
      );
      syncClusterMask(FACE_MASK, facePointersRef.current);
    },
    onPointerMove: (e: React.PointerEvent) => {
      if (!facePointersRef.current.has(e.pointerId)) return;
      e.preventDefault();
      const bit = resolveFaceBitAt(e.currentTarget, e.clientX, e.clientY);
      if (facePointersRef.current.get(e.pointerId) !== bit) {
        facePointersRef.current.set(e.pointerId, bit);
        syncClusterMask(FACE_MASK, facePointersRef.current);
      }
    },
    onPointerUp: (e: React.PointerEvent) => {
      e.preventDefault();
      facePointersRef.current.delete(e.pointerId);
      syncClusterMask(FACE_MASK, facePointersRef.current);
    },
    onPointerCancel: (e: React.PointerEvent) => {
      facePointersRef.current.delete(e.pointerId);
      syncClusterMask(FACE_MASK, facePointersRef.current);
    },
  };

  const DPAD_MASK =
    PAD_BUTTON.DPAD_UP |
    PAD_BUTTON.DPAD_DOWN |
    PAD_BUTTON.DPAD_LEFT |
    PAD_BUTTON.DPAD_RIGHT;

  const resolveDpadBitsAt = (el: Element, x: number, y: number): number => {
    const rect = el.getBoundingClientRect();
    const dx = (x - (rect.left + rect.width / 2)) / (rect.width / 2);
    const dy = (y - (rect.top + rect.height / 2)) / (rect.height / 2);
    if (Math.hypot(dx, dy) < 0.16) return 0;
    let bits = 0;
    if (dy < -0.32) bits |= PAD_BUTTON.DPAD_UP;
    if (dy > 0.32) bits |= PAD_BUTTON.DPAD_DOWN;
    if (dx < -0.32) bits |= PAD_BUTTON.DPAD_LEFT;
    if (dx > 0.32) bits |= PAD_BUTTON.DPAD_RIGHT;
    return bits;
  };

  const dpadClusterHandlers = {
    onPointerDown: (e: React.PointerEvent) => {
      e.preventDefault();
      e.currentTarget.setPointerCapture(e.pointerId);
      dpadPointersRef.current.set(
        e.pointerId,
        resolveDpadBitsAt(e.currentTarget, e.clientX, e.clientY)
      );
      syncClusterMask(DPAD_MASK, dpadPointersRef.current);
    },
    onPointerMove: (e: React.PointerEvent) => {
      if (!dpadPointersRef.current.has(e.pointerId)) return;
      e.preventDefault();
      const bits = resolveDpadBitsAt(e.currentTarget, e.clientX, e.clientY);
      if (dpadPointersRef.current.get(e.pointerId) !== bits) {
        dpadPointersRef.current.set(e.pointerId, bits);
        syncClusterMask(DPAD_MASK, dpadPointersRef.current);
      }
    },
    onPointerUp: (e: React.PointerEvent) => {
      e.preventDefault();
      dpadPointersRef.current.delete(e.pointerId);
      syncClusterMask(DPAD_MASK, dpadPointersRef.current);
    },
    onPointerCancel: (e: React.PointerEvent) => {
      dpadPointersRef.current.delete(e.pointerId);
      syncClusterMask(DPAD_MASK, dpadPointersRef.current);
    },
  };

  const handleButtonDown = (bit: number) => (e: React.PointerEvent) => {
    e.preventDefault();
    e.currentTarget.setPointerCapture(e.pointerId);
    buttonsRef.current |= bit;
    setPressedMask(buttonsRef.current);
    hapticsRef.current.bumperDown();
    sendInputNow();
  };

  const handleButtonUp = (bit: number) => (e: React.PointerEvent) => {
    e.preventDefault();
    buttonsRef.current &= ~bit;
    setPressedMask(buttonsRef.current);
    sendInputNow();
  };

  const handleTriggerDown = (side: 'lt' | 'rt') => (e: React.PointerEvent) => {
    e.preventDefault();
    e.currentTarget.setPointerCapture(e.pointerId);
    if (side === 'lt') {
      ltRef.current = 255;
      setLtPressed(true);
    } else {
      rtRef.current = 255;
      setRtPressed(true);
    }
    hapticsRef.current.triggerDown();
    sendInputNow();
  };

  const handleTriggerUp = (side: 'lt' | 'rt') => (e: React.PointerEvent) => {
    e.preventDefault();
    if (side === 'lt') {
      ltRef.current = 0;
      setLtPressed(false);
    } else {
      rtRef.current = 0;
      setRtPressed(false);
    }
    hapticsRef.current.triggerUp();
    sendInputNow();
  };

  const isPressed = (bit: number) => (pressedMask & bit) !== 0;

  const rootStyle = {
    '--pad-color': lightbarHex,
    '--pad-glow': `rgba(${lightbarRgb[0]}, ${lightbarRgb[1]}, ${lightbarRgb[2]}, 0.42)`,
    '--pad-border': `rgba(${lightbarRgb[0]}, ${lightbarRgb[1]}, ${lightbarRgb[2]}, 0.52)`,
    '--scale': String(scale),
  } as React.CSSProperties;

  if (!connected) {
    return (
      <div className="connect-screen" style={rootStyle}>
        <div className="connect-card">
          <h1>
            <img src="/icon-192.png" alt="IridisPad" style={{ width: 32, height: 32, borderRadius: 8 }} />
            IridisPad Mobile
          </h1>
          <p style={{ fontSize: '0.8rem', color: '#94a3b8' }}>
            Automatically joins the next open player slot on your PC with WebRTC UDP low-latency transport.
          </p>

          {connectError && <div className="error-pill">{connectError}</div>}

          <div>
            <label>Player / Phone Name</label>
            <input
              className="connect-input"
              value={deviceName}
              onChange={(e) => setDeviceName(e.target.value)}
              placeholder="e.g. Alex Phone"
            />
          </div>

          <div>
            <label>6-Digit Session PIN (saved automatically)</label>
            <input
              className="connect-input"
              inputMode="numeric"
              value={pin}
              onChange={(e) => setPin(e.target.value)}
              placeholder="123456"
            />
          </div>

          <div>
            <label>Button Labels Skin</label>
            <div className="seg-group">
              <button
                type="button"
                className={`seg-btn ${skin === 'xbox' ? 'active' : ''}`}
                style={{ flex: 1 }}
                onClick={() => setSkin('xbox')}
              >
                Xbox (A B X Y / LT RT)
              </button>
              <button
                type="button"
                className={`seg-btn ${skin === 'ps4' ? 'active' : ''}`}
                style={{ flex: 1 }}
                onClick={() => setSkin('ps4')}
              >
                PlayStation (✕ ○ □ △ / L2 R2)
              </button>
            </div>
          </div>

          <button
            className="connect-btn"
            disabled={connecting}
            onClick={() => {
              if (!isIosDevice()) enterFullscreenLandscape();
              connectToHub(pin, deviceName, skin);
            }}
          >
            {connecting
              ? 'Connecting...'
              : isIosDevice()
                ? 'Connect & Open Gamepad'
                : 'Connect & Enter Fullscreen Gamepad'}
          </button>

          {isIosDevice() && !isRunningInstalledApp() && (
            <div
              style={{
                fontSize: '0.74rem',
                color: '#bae6fd',
                background: 'rgba(56, 189, 248, 0.1)',
                border: '1px solid rgba(56, 189, 248, 0.28)',
                borderRadius: 10,
                padding: '8px 10px',
                lineHeight: 1.45,
              }}
            >
              <strong>iPhone Fullscreen Tip:</strong> Tap Safari&apos;s <strong>Share</strong> icon &rarr;{' '}
              <strong>Add to Home Screen</strong> to hide the address bar and lock true edge-to-edge landscape!
            </div>
          )}

          {/* Subtle Couch-Party Word-of-Mouth Footer (hidden during fullscreen play) */}
          <div
            style={{
              marginTop: 6,
              paddingTop: 10,
              borderTop: '1px solid rgba(148, 163, 184, 0.16)',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: 8,
              fontSize: '0.72rem',
              color: '#94a3b8',
            }}
          >
            <a
              href="https://josephvibhu.github.io/iridispad/"
              target="_blank"
              rel="noreferrer"
              style={{ color: '#93c5fd', textDecoration: 'none', fontWeight: 600 }}
            >
              Powered by IridisPad • Free Open-Source
            </a>
            <button
              type="button"
              onClick={async () => {
                const url = 'https://josephvibhu.github.io/iridispad/';
                try {
                  if (navigator.share) {
                    await navigator.share({
                      title: 'IridisPad — Turn Any Phone Into a PC Gamepad via QR',
                      text: 'Play PC couch co-op using your phone browser — zero app install, free & open-source!',
                      url,
                    });
                    return;
                  }
                  await navigator.clipboard.writeText(url);
                  setShareFeedback('Link copied!');
                  setTimeout(() => setShareFeedback(null), 2000);
                } catch {}
              }}
              style={{
                background: 'rgba(255, 255, 255, 0.06)',
                color: '#e2e8f0',
                border: '1px solid rgba(148, 163, 184, 0.25)',
                borderRadius: 999,
                padding: '3px 10px',
                fontSize: '0.7rem',
                fontWeight: 600,
                cursor: 'pointer',
              }}
            >
              {shareFeedback ?? 'Share'}
            </button>
          </div>
        </div>
      </div>
    );
  }

  const labels =
    skin === 'ps4'
      ? {
          lt: 'L2', lb: 'L1', rb: 'R1', rt: 'R2',
          guide: 'PS', select: 'Share', start: 'Options', ls: 'L3', rs: 'R3',
          north: '△', east: '○', south: '✕', west: '□',
        }
      : {
          lt: 'LT', lb: 'LB', rb: 'RB', rt: 'RT',
          guide: 'Guide', select: 'Back', start: 'Start', ls: 'LS', rs: 'RS',
          north: 'Y', east: 'B', south: 'A', west: 'X',
        };

  return (
    <div ref={padRootRef} className="pad-root" style={rootStyle}>
      {!isFullscreen && !dismissedFsOverlay && (
        <div className="fs-launch-overlay" onClick={enterFullscreenLandscape}>
          <div className="fs-launch-pill">
            <Maximize size={22} />
            Tap Anywhere for Fullscreen Pad (P{slotNumber})
          </div>
          <p className="fs-launch-sub">
            Hides the top Chrome search bar &amp; bottom Android navigation bar, locks landscape mode,
            and enables Android&apos;s accidental-swipe notification guard.
          </p>
          <button
            type="button"
            className="fs-skip-btn"
            onClick={(e) => {
              e.stopPropagation();
              setDismissedFsOverlay(true);
            }}
          >
            Continue in browser window
          </button>
        </div>
      )}

      {/* Glowing PS4 Synced Lightbar Strip */}
      <div className="ps4-lightbar-wrap">
        <div className={`ps4-lightbar ${flashActive ? 'flash' : ''}`} />
      </div>

      {/* TOP SYMMETRICAL ROW: LT | LB | GUIDE | RB | RT */}
      <div className="top-shoulders-grid">
        <div
          className={`pad-key key-trigger ${ltPressed ? 'pressed' : ''}`}
          onPointerDown={handleTriggerDown('lt')}
          onPointerUp={handleTriggerUp('lt')}
          onPointerCancel={handleTriggerUp('lt')}
        >
          {labels.lt}
        </div>

        <div
          className={`pad-key key-bumper ${isPressed(PAD_BUTTON.L1) ? 'pressed' : ''}`}
          onPointerDown={handleButtonDown(PAD_BUTTON.L1)}
          onPointerUp={handleButtonUp(PAD_BUTTON.L1)}
          onPointerCancel={handleButtonUp(PAD_BUTTON.L1)}
        >
          {labels.lb}
        </div>

        <div className="guide-col">
          <div
            className={`pad-key key-guide ${isPressed(PAD_BUTTON.GUIDE) ? 'pressed' : ''}`}
            onPointerDown={handleButtonDown(PAD_BUTTON.GUIDE)}
            onPointerUp={handleButtonUp(PAD_BUTTON.GUIDE)}
            onPointerCancel={handleButtonUp(PAD_BUTTON.GUIDE)}
          >
            {labels.guide}
          </div>

          <div className="hud-strip">
            <span className="hud-slot-dot" />
            <span>P{slotNumber}</span>
            <span style={{ opacity: 0.4 }}>•</span>
            <span>{targetLabel}</span>
            {udpActive && <span style={{ color: '#38bdf8' }}>• UDP</span>}
            {isGameLed && <span style={{ color: '#93c5fd' }}>• LED</span>}
            <span style={{ opacity: 0.4 }}>•</span>
            <Wifi size={10} color={reconnecting ? '#fbbf24' : '#4ade80'} />
            <span style={{ color: reconnecting ? '#fbbf24' : '#4ade80' }}>
              {reconnecting ? '...' : pingMs !== null ? `${pingMs}ms` : '--'}
            </span>
          </div>
        </div>

        <div
          className={`pad-key key-bumper ${isPressed(PAD_BUTTON.R1) ? 'pressed' : ''}`}
          onPointerDown={handleButtonDown(PAD_BUTTON.R1)}
          onPointerUp={handleButtonUp(PAD_BUTTON.R1)}
          onPointerCancel={handleButtonUp(PAD_BUTTON.R1)}
        >
          {labels.rb}
        </div>

        <div
          className={`pad-key key-trigger ${rtPressed ? 'pressed' : ''}`}
          onPointerDown={handleTriggerDown('rt')}
          onPointerUp={handleTriggerUp('rt')}
          onPointerCancel={handleTriggerUp('rt')}
        >
          {labels.rt}
        </div>
      </div>

      {/* LOWER SYMMETRICAL 3-COLUMN PLAY SURFACE */}
      <div className="main-play-grid">
        {/* LEFT COLUMN: Zero-Render Left Stick (+ optional D-Pad) */}
        <div className="left-zone">
          {showDpad && (
            <div className="dpad-mini-cluster" {...dpadClusterHandlers}>
              <div className={`pad-key dpad-btn up ${isPressed(PAD_BUTTON.DPAD_UP) ? 'pressed' : ''}`}>▲</div>
              <div className={`pad-key dpad-btn down ${isPressed(PAD_BUTTON.DPAD_DOWN) ? 'pressed' : ''}`}>▼</div>
              <div className={`pad-key dpad-btn left ${isPressed(PAD_BUTTON.DPAD_LEFT) ? 'pressed' : ''}`}>◀</div>
              <div className={`pad-key dpad-btn right ${isPressed(PAD_BUTTON.DPAD_RIGHT) ? 'pressed' : ''}`}>▶</div>
            </div>
          )}

          <div ref={leftZoneRef} className="stick-zone">
            <div ref={leftKnobRef} className="stick-knob" style={{ willChange: 'transform' }} />
          </div>
        </div>

        {/* CENTER COLUMN */}
        <div className="center-zone">
          <div className="center-pills-grid">
            <div
              className={`pad-key key-pill ${isPressed(PAD_BUTTON.SELECT) ? 'pressed' : ''}`}
              onPointerDown={handleButtonDown(PAD_BUTTON.SELECT)}
              onPointerUp={handleButtonUp(PAD_BUTTON.SELECT)}
              onPointerCancel={handleButtonUp(PAD_BUTTON.SELECT)}
            >
              {labels.select}
            </div>
            <div
              className={`pad-key key-pill ${isPressed(PAD_BUTTON.START) ? 'pressed' : ''}`}
              onPointerDown={handleButtonDown(PAD_BUTTON.START)}
              onPointerUp={handleButtonUp(PAD_BUTTON.START)}
              onPointerCancel={handleButtonUp(PAD_BUTTON.START)}
            >
              {labels.start}
            </div>
            <div
              className={`pad-key key-pill ${isPressed(PAD_BUTTON.L3) ? 'pressed' : ''}`}
              onPointerDown={handleButtonDown(PAD_BUTTON.L3)}
              onPointerUp={handleButtonUp(PAD_BUTTON.L3)}
              onPointerCancel={handleButtonUp(PAD_BUTTON.L3)}
            >
              {labels.ls}
            </div>
            <div
              className={`pad-key key-pill ${isPressed(PAD_BUTTON.R3) ? 'pressed' : ''}`}
              onPointerDown={handleButtonDown(PAD_BUTTON.R3)}
              onPointerUp={handleButtonUp(PAD_BUTTON.R3)}
              onPointerCancel={handleButtonUp(PAD_BUTTON.R3)}
            >
              {labels.rs}
            </div>
          </div>

          <div className="center-bottom-row">
            <div className="util-stack">
              {!isFullscreen && (
                <button
                  type="button"
                  className="mini-btn highlight"
                  onClick={enterFullscreenLandscape}
                >
                  <Maximize size={11} /> Full
                </button>
              )}
              <button type="button" className="mini-btn" onClick={() => setShowSettings(true)}>
                <Settings size={11} /> Setup
              </button>
            </div>

            <div ref={rightZoneRef} className="stick-zone right-stick">
              <div ref={rightKnobRef} className="stick-knob" style={{ willChange: 'transform' }} />
            </div>
          </div>
        </div>

        {/* RIGHT COLUMN */}
        <div className="right-zone">
          <div className="face-diamond" {...faceClusterHandlers}>
            <div className={`pad-key face-rect-btn north ${isPressed(PAD_BUTTON.NORTH) ? 'pressed' : ''}`}>
              {labels.north}
            </div>
            <div className={`pad-key face-rect-btn west ${isPressed(PAD_BUTTON.WEST) ? 'pressed' : ''}`}>
              {labels.west}
            </div>
            <div className={`pad-key face-rect-btn east ${isPressed(PAD_BUTTON.EAST) ? 'pressed' : ''}`}>
              {labels.east}
            </div>
            <div className={`pad-key face-rect-btn south ${isPressed(PAD_BUTTON.SOUTH) ? 'pressed' : ''}`}>
              {labels.south}
            </div>
          </div>
        </div>
      </div>

      <div className="portrait-banner">Rotate phone to Landscape for best FC26 grip</div>

      {/* Settings Modal */}
      {showSettings && (
        <div className="settings-modal" onClick={() => setShowSettings(false)}>
          <div className="settings-card" onClick={(e) => e.stopPropagation()}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <h2 style={{ fontSize: '0.98rem' }}>Mobile Pad Settings (Player {slotNumber})</h2>
              <button type="button" className="mini-btn" onClick={() => setShowSettings(false)}>
                <X size={14} />
              </button>
            </div>

            <div className="settings-row">
              <span>Transport Link</span>
              <strong style={{ color: udpActive ? '#38bdf8' : '#4ade80' }}>
                {udpActive ? 'WebRTC UDP (Unordered)' : 'Binary WebSocket (TCP_NODELAY)'}
              </strong>
            </div>

            <div className="settings-row">
              <span>Button Labels Skin</span>
              <div className="seg-group">
                <button
                  type="button"
                  className={`seg-btn ${skin === 'xbox' ? 'active' : ''}`}
                  onClick={() => setSkin('xbox')}
                >
                  Xbox
                </button>
                <button
                  type="button"
                  className={`seg-btn ${skin === 'ps4' ? 'active' : ''}`}
                  onClick={() => setSkin('ps4')}
                >
                  PS4
                </button>
              </div>
            </div>

            <div className="settings-row">
              <span>Button Scale ({Math.round(scale * 100)}%)</span>
              <input
                type="range"
                min="0.82"
                max="1.12"
                step="0.02"
                value={scale}
                onChange={(e) => setScale(Number(e.target.value))}
              />
            </div>

            <div className="settings-row">
              <span>Stick Deadzone ({Math.round(deadzone * 100)}%)</span>
              <input
                type="range"
                min="0.02"
                max="0.16"
                step="0.01"
                value={deadzone}
                onChange={(e) => setDeadzone(Number(e.target.value))}
              />
            </div>

            <div className="settings-row">
              <span>Show D-Pad (FC26 Tactics)</span>
              <input
                type="checkbox"
                checked={showDpad}
                onChange={(e) => setShowDpad(e.target.checked)}
              />
            </div>

            <div className="settings-row">
              <span>Floating Left Stick Origin</span>
              <input
                type="checkbox"
                checked={floatingStick}
                onChange={(e) => setFloatingStick(e.target.checked)}
              />
            </div>

            <div className="settings-row">
              <span>Precision Dribbling Curve</span>
              <input
                type="checkbox"
                checked={precisionCurve}
                onChange={(e) => setPrecisionCurve(e.target.checked)}
              />
            </div>

            <div className="settings-row">
              <span>Haptic Strength</span>
              <div className="seg-group">
                {(['light', 'medium', 'strong', 'max'] as HapticStrength[]).map((lvl) => (
                  <button
                    key={lvl}
                    type="button"
                    className={`seg-btn ${hapticStrength === lvl ? 'active' : ''}`}
                    style={{ padding: '5px 8px', textTransform: 'capitalize' }}
                    onClick={() => {
                      setHapticStrength(lvl);
                      hapticsRef.current.strength = lvl;
                      hapticsRef.current.testShowcase();
                    }}
                  >
                    {lvl}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <span>Tactile Button &amp; Trigger Haptics</span>
              <input
                type="checkbox"
                checked={touchHaptics}
                onChange={(e) => setTouchHaptics(e.target.checked)}
              />
            </div>

            <div className="settings-row">
              <span>Analog Stick Outer-Rim Tick</span>
              <input
                type="checkbox"
                checked={rimTickHaptics}
                onChange={(e) => setRimTickHaptics(e.target.checked)}
              />
            </div>

            <div className="settings-row">
              <span>Dual-Motor Game Rumble (PWM)</span>
              <input
                type="checkbox"
                checked={gameRumble}
                onChange={(e) => setGameRumble(e.target.checked)}
              />
            </div>

            <button
              type="button"
              className="mini-btn highlight"
              style={{ width: '100%', padding: '8px 12px' }}
              onClick={() => hapticsRef.current.testShowcase()}
            >
              <Zap size={13} /> Test Dual-Motor Haptic Feel
            </button>

            <div className="settings-row" style={{ fontSize: '0.78rem', color: '#94a3b8' }}>
              <span>Synced Lightbar Color</span>
              <span style={{ color: lightbarHex, fontWeight: 800 }}>
                {lightbarHex} {isGameLed ? '(Live Game LED)' : '(Hub Sync)'}
              </span>
            </div>

            <div className="settings-tip">
              <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontWeight: 700, marginBottom: 4, color: '#93c5fd' }}>
                <Shield size={13} />
                Pro Tips
              </div>
              <strong>1. Auto-Join App:</strong> Chrome menu (⋮) → <em>Add to Home screen</em>.
              <br />
              <strong>2. Lock Notification Shade:</strong> Enable Android <em>App Pinning</em> in Security settings.
            </div>

            <div style={{ display: 'flex', gap: 8 }}>
              <button
                type="button"
                className="connect-btn"
                style={{ flex: 1 }}
                onClick={() => {
                  setShowSettings(false);
                  enterFullscreenLandscape();
                }}
              >
                Enter Fullscreen
              </button>

              {installPromptEvent && (
                <button
                  type="button"
                  className="connect-btn"
                  style={{ flex: 1, background: '#16a34a' }}
                  onClick={async () => {
                    installPromptEvent.prompt();
                    await installPromptEvent.userChoice;
                    setInstallPromptEvent(null);
                  }}
                >
                  Install App
                </button>
              )}
            </div>

            <button
              type="button"
              className="connect-btn"
              style={{ background: '#dc2626' }}
              onClick={() => {
                userDisconnectedRef.current = true;
                closeWebRtc();
                wsRef.current?.close(1000, 'User disconnect');
                setShowSettings(false);
              }}
            >
              Disconnect Controller
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
