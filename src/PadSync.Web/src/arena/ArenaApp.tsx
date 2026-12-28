import React, { useEffect, useRef, useState } from 'react';
import { Activity, ArrowLeft, Bot, Gamepad2, RotateCcw, Trophy, Zap } from 'lucide-react';

const PLAYER_COLORS = ['#0070FF', '#FF2442', '#00E065', '#E040FB'];
const BUTTON_NAMES = [
  '✕/A', '○/B', '□/X', '△/Y',
  'L1', 'R1', 'L2', 'R2',
  'SHR', 'OPT', 'L3', 'R3',
  '▲', '▼', '◀', '▶', 'PS',
];

interface LivePadView {
  index: number;
  id: string;
  lx: number;
  ly: number;
  rx: number;
  ry: number;
  lt: number;
  rt: number;
  buttons: boolean[];
  hasRumble: boolean;
}

interface PlayerEntity {
  slot: number; // 0..3
  team: 0 | 1; // 0 = Blue/Green (Left), 1 = Red/Pink (Right)
  x: number;
  y: number;
  vx: number;
  vy: number;
  facingX: number;
  facingY: number;
  stamina: number;
  shotCharge: number;
  dashCooldown: number;
  spinTimer: number;
  color: string;
  isBot?: boolean;
}

interface Particle {
  x: number;
  y: number;
  vx: number;
  vy: number;
  life: number;
  color: string;
  size: number;
}

const W = 1200;
const H = 675;
const FIELD_PAD = 46;
const GOAL_TOP = H / 2 - 95;
const GOAL_BOT = H / 2 + 95;
const PLAYER_R = 20;
const BALL_R = 12;

function triggerPadRumble(index: number, strong: number, weak: number, durationMs: number) {
  try {
    const gp = navigator.getGamepads()[index] as any;
    if (gp?.vibrationActuator?.playEffect) {
      gp.vibrationActuator.playEffect('dual-rumble', {
        startDelay: 0,
        duration: durationMs,
        weakMagnitude: weak,
        strongMagnitude: strong,
      });
    }
  } catch {
    // Not supported on some browsers/pads
  }
}

export default function ArenaApp() {
  const [tab, setTab] = useState<'pitch' | 'inspector'>('pitch');
  const [aiBotEnabled, setAiBotEnabled] = useState(true);
  const [score, setScore] = useState<[number, number]>([0, 0]);
  const [bannerText, setBannerText] = useState<string | null>(null);
  const [livePads, setLivePads] = useState<LivePadView[]>([]);
  const [hubTelemetry, setHubTelemetry] = useState<{
    btRating: string;
    btPollHz: number;
    mobilePing: number | null;
    mobileJitter: number | null;
    mobileUdp: boolean;
    dropped: number;
  } | null>(null);

  useEffect(() => {
    let alive = true;
    const poll = async () => {
      try {
        const res = await fetch('/api/state');
        if (!res.ok || !alive) return;
        const st = await res.json();
        const mob = (st.slots || []).find((s: any) => s.kind === 'MobileVirtual');
        setHubTelemetry({
          btRating: st.system?.bluetoothHealth?.rating ?? 'Idle',
          btPollHz: st.system?.bluetoothHealth?.effectivePollHz ?? 250,
          mobilePing: mob?.pingMs ?? null,
          mobileJitter: mob?.jitterMs ?? null,
          mobileUdp: Boolean(mob?.usesWebRtcUdp),
          dropped: mob?.droppedPackets ?? 0,
        });
      } catch {}
    };
    poll();
    const t = window.setInterval(poll, 2000);
    return () => {
      alive = false;
      clearInterval(t);
    };
  }, []);

  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const aiBotRef = useRef(aiBotEnabled);
  aiBotRef.current = aiBotEnabled;

  // Game world state in ref for 60fps zero-react-overhead Canvas loop
  const worldRef = useRef({
    players: new Map<number, PlayerEntity>(),
    bot: {
      slot: 99,
      team: 1 as 0 | 1,
      x: W - 260,
      y: H / 2,
      vx: 0,
      vy: 0,
      facingX: -1,
      facingY: 0,
      stamina: 100,
      shotCharge: 0,
      dashCooldown: 0,
      spinTimer: 0,
      color: '#FF9100',
      isBot: true,
    } as PlayerEntity,
    ball: { x: W / 2, y: H / 2, vx: 0, vy: 0, lastTouchColor: '#ffffff' },
    particles: [] as Particle[],
    goalFreezeFrames: 0,
    prevButtons: new Map<number, boolean[]>(),
  });

  const resetPositions = (kickoffOnly = false) => {
    const w = worldRef.current;
    w.ball = { x: W / 2, y: H / 2, vx: 0, vy: 0, lastTouchColor: '#ffffff' };
    w.bot.x = W - 260;
    w.bot.y = H / 2;
    w.bot.vx = 0;
    w.bot.vy = 0;

    const spawns: [number, number][] = [
      [290, H / 2],
      [W - 290, H / 2],
      [230, H / 2 - 120],
      [W - 230, H / 2 + 120],
    ];
    w.players.forEach((p, idx) => {
      const [sx, sy] = spawns[idx % 4];
      p.x = sx;
      p.y = sy;
      p.vx = 0;
      p.vy = 0;
      p.shotCharge = 0;
      p.stamina = 100;
    });

    if (!kickoffOnly) {
      setScore([0, 0]);
      setBannerText(null);
    }
  };

  useEffect(() => {
    let rafId = 0;
    let frameCount = 0;

    const spawnParticles = (x: number, y: number, color: string, count: number, speed = 7) => {
      const list = worldRef.current.particles;
      for (let i = 0; i < count; i++) {
        const a = Math.random() * Math.PI * 2;
        const s = (0.3 + Math.random() * 0.9) * speed;
        list.push({
          x,
          y,
          vx: Math.cos(a) * s,
          vy: Math.sin(a) * s,
          life: 1,
          color,
          size: 3 + Math.random() * 4,
        });
      }
    };

    const tick = () => {
      frameCount++;
      const gps = navigator.getGamepads ? navigator.getGamepads() : [];
      const activePads: LivePadView[] = [];
      const world = worldRef.current;
      const connectedIndices = new Set<number>();

      for (let i = 0; i < Math.min(4, gps.length); i++) {
        const gp = gps[i];
        if (!gp || !gp.connected) continue;
        connectedIndices.add(i);

        const lx = Math.abs(gp.axes[0] ?? 0) > 0.05 ? gp.axes[0] : 0;
        const ly = Math.abs(gp.axes[1] ?? 0) > 0.05 ? gp.axes[1] : 0;
        const rx = Math.abs(gp.axes[2] ?? 0) > 0.05 ? gp.axes[2] : 0;
        const ry = Math.abs(gp.axes[3] ?? 0) > 0.05 ? gp.axes[3] : 0;

        // Standard Gamepad mapping: buttons[6]=L2, buttons[7]=R2
        const lt = gp.buttons[6]?.value ?? 0;
        const rt = gp.buttons[7]?.value ?? 0;
        const btns = Array.from({ length: 17 }, (_, bi) => Boolean(gp.buttons[bi]?.pressed));

        activePads.push({
          index: i,
          id: gp.id,
          lx,
          ly,
          rx,
          ry,
          lt,
          rt,
          buttons: btns,
          hasRumble: Boolean((gp as any).vibrationActuator),
        });

        // Ensure player entity exists for this slot
        if (!world.players.has(i)) {
          const team: 0 | 1 = i % 2 === 0 ? 0 : 1;
          world.players.set(i, {
            slot: i,
            team,
            x: team === 0 ? 290 : W - 290,
            y: H / 2 + (i >= 2 ? 90 : 0),
            vx: 0,
            vy: 0,
            facingX: team === 0 ? 1 : -1,
            facingY: 0,
            stamina: 100,
            shotCharge: 0,
            dashCooldown: 0,
            spinTimer: 0,
            color: PLAYER_COLORS[i % 4],
          });
        }
      }

      // Remove disconnected slots
      for (const k of Array.from(world.players.keys())) {
        if (!connectedIndices.has(k)) world.players.delete(k);
      }

      // Update React inspector UI at ~30fps so Canvas stays locked at 60fps
      if (frameCount % 2 === 0) {
        setLivePads(activePads);
      }

      // Run football pitch simulation
      const canvas = canvasRef.current;
      if (canvas) {
        stepFootballPhysics(activePads, spawnParticles);
        renderPitch(canvas, world, aiBotRef.current && world.players.size <= 1);
      }

      rafId = requestAnimationFrame(tick);
    };

    const stepFootballPhysics = (
      pads: LivePadView[],
      spawnParticles: (x: number, y: number, color: string, count: number, speed?: number) => void
    ) => {
      const world = worldRef.current;
      const ball = world.ball;

      if (world.goalFreezeFrames > 0) {
        world.goalFreezeFrames--;
        if (world.goalFreezeFrames === 0) {
          setBannerText(null);
          resetPositions(true);
        }
      }

      // Update each connected controller's player
      for (const pad of pads) {
        const p = world.players.get(pad.index);
        if (!p) continue;
        const prev = world.prevButtons.get(pad.index) ?? [];

        // Combine Left Stick + D-Pad
        let mx = pad.lx;
        let my = pad.ly;
        if (pad.buttons[12]) my -= 1;
        if (pad.buttons[13]) my += 1;
        if (pad.buttons[14]) mx -= 1;
        if (pad.buttons[15]) mx += 1;
        const mag = Math.hypot(mx, my);
        if (mag > 1) {
          mx /= mag;
          my /= mag;
        }

        if (mag > 0.12) {
          p.facingX = mx / Math.max(mag, 0.001);
          p.facingY = my / Math.max(mag, 0.001);
        }

        // Sprint on R2 / RT
        const sprinting = pad.rt > 0.25 && p.stamina > 5;
        const speed = sprinting ? 7.6 : 5.0;
        if (sprinting && mag > 0.15) {
          p.stamina = Math.max(0, p.stamina - 0.65);
          if (Math.random() < 0.35) spawnParticles(p.x, p.y, p.color, 1, 2.2);
        } else {
          p.stamina = Math.min(100, p.stamina + 0.45);
        }

        p.vx = p.vx * 0.72 + mx * speed * 0.28;
        p.vy = p.vy * 0.72 + my * speed * 0.28;

        // Right stick or R1 skill spin!
        if (Math.hypot(pad.rx, pad.ry) > 0.65 || (pad.buttons[5] && !prev[5])) {
          if (p.spinTimer <= 0) {
            p.spinTimer = 18;
            spawnParticles(p.x, p.y, '#ffffff', 6, 4);
          }
        }
        if (p.spinTimer > 0) p.spinTimer--;
        if (p.dashCooldown > 0) p.dashCooldown--;

        const distBall = Math.hypot(ball.x - p.x, ball.y - p.y);
        const nearBall = distBall < PLAYER_R + BALL_R + 18;

        // ✕ / A (button 0): Pass / Steal
        if (pad.buttons[0] && !prev[0]) {
          if (nearBall) {
            ball.vx = p.facingX * 12.5 + p.vx * 0.4;
            ball.vy = p.facingY * 12.5 + p.vy * 0.4;
            ball.lastTouchColor = p.color;
            spawnParticles(ball.x, ball.y, p.color, 8, 4.5);
            triggerPadRumble(pad.index, 0.2, 0.5, 65);
          }
        }

        // ○ / B (button 1): Hold to charge Power Shot, release to blast!
        if (pad.buttons[1]) {
          p.shotCharge = Math.min(1, p.shotCharge + 0.045);
        } else if (prev[1] && p.shotCharge > 0) {
          if (nearBall) {
            const power = 12 + p.shotCharge * 12;
            ball.vx = p.facingX * power;
            ball.vy = p.facingY * power;
            ball.lastTouchColor = p.color;
            spawnParticles(ball.x, ball.y, '#ffd600', 14, 6.5);
            triggerPadRumble(pad.index, 0.75, 0.4, 120);
          }
          p.shotCharge = 0;
        }

        // □ / X (button 2): Slide Dash / Lob (also cancels shot charge for Fake Shot!)
        if (pad.buttons[2] && !prev[2] && p.dashCooldown <= 0) {
          p.shotCharge = 0;
          p.vx += p.facingX * 10.5;
          p.vy += p.facingY * 10.5;
          p.dashCooldown = 34;
          spawnParticles(p.x, p.y, p.color, 7, 4);
          if (nearBall) {
            ball.vx = p.facingX * 14.5;
            ball.vy = p.facingY * 14.5;
            ball.lastTouchColor = p.color;
          }
        }

        // △ / Y (button 3): Through-ball burst
        if (pad.buttons[3] && !prev[3] && nearBall) {
          ball.vx = p.facingX * 16;
          ball.vy = p.facingY * 16;
          ball.lastTouchColor = p.color;
          spawnParticles(ball.x, ball.y, '#34d399', 10, 5.5);
          triggerPadRumble(pad.index, 0.35, 0.6, 80);
        }

        // L1 (button 4): Quick team switch in free-play
        if (pad.buttons[4] && !prev[4]) {
          p.team = p.team === 0 ? 1 : 0;
        }

        world.prevButtons.set(pad.index, pad.buttons);
      }

      // Build list of all active entities (real players + optional AI training bot when <=1 player)
      const entities: PlayerEntity[] = Array.from(world.players.values());
      if (aiBotRef.current && entities.length <= 1) {
        const bot = world.bot;
        const targetX = ball.x > W * 0.35 ? ball.x + 18 : W - 180;
        const targetY = ball.y;
        const dx = targetX - bot.x;
        const dy = targetY - bot.y;
        const d = Math.hypot(dx, dy) || 1;
        bot.vx = bot.vx * 0.8 + (dx / d) * 3.8 * 0.2;
        bot.vy = bot.vy * 0.8 + (dy / d) * 3.8 * 0.2;
        bot.facingX = dx / d;
        bot.facingY = dy / d;
        entities.push(bot);
      }

      // Move players & handle player-ball collision / dribbling
      for (const p of entities) {
        p.x = Math.max(FIELD_PAD + PLAYER_R, Math.min(W - FIELD_PAD - PLAYER_R, p.x + p.vx));
        p.y = Math.max(FIELD_PAD + PLAYER_R, Math.min(H - FIELD_PAD - PLAYER_R, p.y + p.vy));

        const dx = ball.x - p.x;
        const dy = ball.y - p.y;
        const dist = Math.hypot(dx, dy);
        const minDist = PLAYER_R + BALL_R;
        if (dist < minDist && dist > 0.001) {
          const nx = dx / dist;
          const ny = dy / dist;
          ball.x = p.x + nx * (minDist + 1);
          ball.y = p.y + ny * (minDist + 1);
          ball.vx = nx * 4.5 + p.vx * 1.15;
          ball.vy = ny * 4.5 + p.vy * 1.15;
          ball.lastTouchColor = p.color;
        }
      }

      // Ball physics & goal checks
      if (world.goalFreezeFrames === 0) {
        ball.x += ball.vx;
        ball.y += ball.vy;
        ball.vx *= 0.976;
        ball.vy *= 0.976;

        const inGoalY = ball.y > GOAL_TOP && ball.y < GOAL_BOT;

        // Top / bottom walls
        if (ball.y - BALL_R < FIELD_PAD) {
          ball.y = FIELD_PAD + BALL_R;
          ball.vy = Math.abs(ball.vy) * 0.82;
        } else if (ball.y + BALL_R > H - FIELD_PAD) {
          ball.y = H - FIELD_PAD - BALL_R;
          ball.vy = -Math.abs(ball.vy) * 0.82;
        }

        // Left wall / Left goal (Team Right scores!)
        if (ball.x - BALL_R < FIELD_PAD) {
          if (inGoalY) {
            setScore(([l, r]) => [l, r + 1]);
            setBannerText('GOAL! RED / PINK TEAM SCORES!');
            world.goalFreezeFrames = 95;
            spawnParticles(FIELD_PAD, ball.y, '#FF2442', 42, 10);
            pads.forEach((p) => triggerPadRumble(p.index, 0.9, 0.9, 260));
          } else {
            ball.x = FIELD_PAD + BALL_R;
            ball.vx = Math.abs(ball.vx) * 0.82;
          }
        }

        // Right wall / Right goal (Team Left scores!)
        if (ball.x + BALL_R > W - FIELD_PAD) {
          if (inGoalY) {
            setScore(([l, r]) => [l + 1, r]);
            setBannerText('GOAL! BLUE / GREEN TEAM SCORES!');
            world.goalFreezeFrames = 95;
            spawnParticles(W - FIELD_PAD, ball.y, '#0070FF', 42, 10);
            pads.forEach((p) => triggerPadRumble(p.index, 0.9, 0.9, 260));
          } else {
            ball.x = W - FIELD_PAD - BALL_R;
            ball.vx = -Math.abs(ball.vx) * 0.82;
          }
        }
      }

      // Particles update
      for (let i = world.particles.length - 1; i >= 0; i--) {
        const pt = world.particles[i];
        pt.x += pt.vx;
        pt.y += pt.vy;
        pt.vx *= 0.93;
        pt.vy *= 0.93;
        pt.life -= 0.032;
        if (pt.life <= 0) world.particles.splice(i, 1);
      }
    };

    const renderPitch = (
      canvas: HTMLCanvasElement,
      world: typeof worldRef.current,
      showBot: boolean
    ) => {
      const ctx = canvas.getContext('2d');
      if (!ctx) return;

      // Mowed pitch stripes
      const stripeCount = 12;
      const stripeW = W / stripeCount;
      for (let i = 0; i < stripeCount; i++) {
        ctx.fillStyle = i % 2 === 0 ? '#0f3b22' : '#124427';
        ctx.fillRect(i * stripeW, 0, stripeW + 1, H);
      }

      // Pitch lines
      ctx.strokeStyle = 'rgba(255,255,255,0.42)';
      ctx.lineWidth = 3;
      ctx.strokeRect(FIELD_PAD, FIELD_PAD, W - FIELD_PAD * 2, H - FIELD_PAD * 2);

      // Halfway line + center circle
      ctx.beginPath();
      ctx.moveTo(W / 2, FIELD_PAD);
      ctx.lineTo(W / 2, H - FIELD_PAD);
      ctx.stroke();

      ctx.beginPath();
      ctx.arc(W / 2, H / 2, 82, 0, Math.PI * 2);
      ctx.stroke();

      // Penalty boxes
      ctx.strokeRect(FIELD_PAD, H / 2 - 150, 145, 300);
      ctx.strokeRect(W - FIELD_PAD - 145, H / 2 - 150, 145, 300);

      // Goals
      ctx.fillStyle = 'rgba(0, 112, 255, 0.18)';
      ctx.fillRect(10, GOAL_TOP, FIELD_PAD - 10, GOAL_BOT - GOAL_TOP);
      ctx.strokeStyle = '#60a5fa';
      ctx.strokeRect(10, GOAL_TOP, FIELD_PAD - 10, GOAL_BOT - GOAL_TOP);

      ctx.fillStyle = 'rgba(255, 36, 66, 0.18)';
      ctx.fillRect(W - FIELD_PAD, GOAL_TOP, FIELD_PAD - 10, GOAL_BOT - GOAL_TOP);
      ctx.strokeStyle = '#fb7185';
      ctx.strokeRect(W - FIELD_PAD, GOAL_TOP, FIELD_PAD - 10, GOAL_BOT - GOAL_TOP);

      // Particles
      for (const pt of world.particles) {
        ctx.globalAlpha = Math.max(0, pt.life);
        ctx.fillStyle = pt.color;
        ctx.beginPath();
        ctx.arc(pt.x, pt.y, pt.size, 0, Math.PI * 2);
        ctx.fill();
      }
      ctx.globalAlpha = 1;

      // Players
      const entities: PlayerEntity[] = Array.from(world.players.values());
      if (showBot) entities.push(world.bot);

      for (const p of entities) {
        // Stamina / lightbar outer halo
        ctx.beginPath();
        ctx.arc(p.x, p.y, PLAYER_R + 6, -Math.PI / 2, -Math.PI / 2 + (Math.PI * 2 * p.stamina) / 100);
        ctx.strokeStyle = p.color;
        ctx.lineWidth = 4;
        ctx.stroke();

        // Shot charge bar underneath
        if (p.shotCharge > 0.02) {
          ctx.fillStyle = 'rgba(0,0,0,0.6)';
          ctx.fillRect(p.x - 24, p.y + PLAYER_R + 10, 48, 7);
          ctx.fillStyle = p.shotCharge > 0.75 ? '#ff2442' : '#ffd600';
          ctx.fillRect(p.x - 24, p.y + PLAYER_R + 10, 48 * p.shotCharge, 7);
        }

        // Player body
        ctx.save();
        ctx.shadowColor = p.color;
        ctx.shadowBlur = 18;
        ctx.fillStyle = p.color;
        ctx.beginPath();
        ctx.arc(p.x, p.y, PLAYER_R, 0, Math.PI * 2);
        ctx.fill();
        ctx.restore();

        ctx.strokeStyle = p.team === 0 ? '#dbeafe' : '#ffe4e6';
        ctx.lineWidth = 3;
        ctx.stroke();

        // Facing arrow
        const angle = Math.atan2(p.facingY, p.facingX) + (p.spinTimer > 0 ? p.spinTimer * 0.45 : 0);
        ctx.fillStyle = '#ffffff';
        ctx.beginPath();
        ctx.arc(
          p.x + Math.cos(angle) * (PLAYER_R - 4),
          p.y + Math.sin(angle) * (PLAYER_R - 4),
          4.5,
          0,
          Math.PI * 2
        );
        ctx.fill();

        // Label (P1..P4 / BOT)
        ctx.fillStyle = '#ffffff';
        ctx.font = 'bold 13px Inter, sans-serif';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(p.isBot ? 'BOT' : `P${p.slot + 1}`, p.x, p.y);
      }

      // Football
      const b = world.ball;
      ctx.save();
      ctx.shadowColor = b.lastTouchColor;
      ctx.shadowBlur = 16;
      ctx.fillStyle = '#ffffff';
      ctx.beginPath();
      ctx.arc(b.x, b.y, BALL_R, 0, Math.PI * 2);
      ctx.fill();
      ctx.restore();
      ctx.strokeStyle = '#0f172a';
      ctx.lineWidth = 2.5;
      ctx.stroke();

      // Empty hint directly on pitch if no controller pressed yet
      if (world.players.size === 0) {
        ctx.fillStyle = 'rgba(7, 11, 20, 0.72)';
        ctx.fillRect(W / 2 - 290, H / 2 - 44, 580, 88);
        ctx.strokeStyle = '#3b82f6';
        ctx.lineWidth = 2;
        ctx.strokeRect(W / 2 - 290, H / 2 - 44, 580, 88);
        ctx.fillStyle = '#f8fafc';
        ctx.font = 'bold 20px Inter, sans-serif';
        ctx.textAlign = 'center';
        ctx.fillText('Press ANY button on your PS4 or Phone Controller to join!', W / 2, H / 2 - 8);
        ctx.fillStyle = '#94a3b8';
        ctx.font = '14px Inter, sans-serif';
        ctx.fillText('Windows browsers wake Gamepad API on first button press • Up to 4 players!', W / 2, H / 2 + 18);
      }
    };

    rafId = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(rafId);
  }, []);

  return (
    <div className="arena-shell">
      <header className="arena-header">
        <div className="arena-title">
          <img src="/icon-192.png" alt="IridisPad" style={{ width: 36, height: 36, borderRadius: 10 }} />
          <div>
            <h1>IridisPad 4P Football &amp; Controller Test Arena</h1>
            <p>Tests real Windows PS4 HID + ViGEmBus Mobile Xbox/DS4 controllers simultaneously</p>
          </div>
        </div>

        <div className="tab-group">
          <button
            className={`btn ${tab === 'pitch' ? 'active' : ''}`}
            onClick={() => setTab('pitch')}
          >
            <Trophy size={15} /> FC Mini Pitch (4P)
          </button>
          <button
            className={`btn ${tab === 'inspector' ? 'active' : ''}`}
            onClick={() => setTab('inspector')}
          >
            <Activity size={15} /> Hardware Input Tester ({livePads.length})
          </button>
          <button className="btn" onClick={() => setAiBotEnabled((v) => !v)}>
            <Bot size={15} /> AI Bot: {aiBotEnabled ? 'ON' : 'OFF'}
          </button>
          <button className="btn" onClick={() => resetPositions(false)}>
            <RotateCcw size={15} /> Reset Match
          </button>
          <a className="btn" href="/">
            <ArrowLeft size={15} /> Hub Dashboard
          </a>
        </div>
      </header>

      {tab === 'pitch' && (
        <>
          <div className="scoreboard">
            <div className="team-score" style={{ color: '#60a5fa' }}>
              <span>BLUE / GREEN (P1, P3)</span>
              <span className="score-num">{score[0]}</span>
            </div>

            <div style={{ textAlign: 'center', fontWeight: 800, color: bannerText ? '#4ade80' : '#94a3b8' }}>
              {bannerText || `${livePads.length} Active Hardware Controller${livePads.length === 1 ? '' : 's'} Connected`}
            </div>

            <div className="team-score" style={{ color: '#fb7185' }}>
              <span className="score-num">{score[1]}</span>
              <span>RED / PINK (P2, P4{aiBotEnabled && livePads.length <= 1 ? ' + BOT' : ''})</span>
            </div>
          </div>

          <div className="pitch-wrap">
            <canvas ref={canvasRef} width={W} height={H} className="pitch-canvas" />
          </div>

          <div className="controls-bar">
            <div>
              <span className="kb-tag">L-Stick / D-Pad</span>Dribble
              <span className="kb-tag" style={{ marginLeft: 10 }}>R2 / RT</span>Sprint
              <span className="kb-tag" style={{ marginLeft: 10 }}>✕ / A</span>Pass / Tackle
              <span className="kb-tag" style={{ marginLeft: 10 }}>Hold ○ / B</span>Power Shot
              <span className="kb-tag" style={{ marginLeft: 10 }}>□ / X</span>Dash / Fake-Shot Cancel
              <span className="kb-tag" style={{ marginLeft: 10 }}>△ / Y</span>Through Kick
              <span className="kb-tag" style={{ marginLeft: 10 }}>R-Stick / R1</span>Skill Spin
              <span className="kb-tag" style={{ marginLeft: 10 }}>L1</span>Swap Team
            </div>
            {hubTelemetry && (
              <div style={{ display: 'flex', gap: 12, fontSize: '0.74rem', color: '#cbd5e1' }}>
                <span>
                  BT Health:{' '}
                  <strong style={{ color: hubTelemetry.btRating === 'Congested' ? '#fb7185' : '#4ade80' }}>
                    {hubTelemetry.btRating} ({hubTelemetry.btPollHz}Hz)
                  </strong>
                </span>
                {hubTelemetry.mobilePing !== null && (
                  <span>
                    Phone ({hubTelemetry.mobileUdp ? 'UDP' : 'WS'}):{' '}
                    <strong style={{ color: '#38bdf8' }}>{hubTelemetry.mobilePing}ms</strong> • Jitter{' '}
                    <strong>{hubTelemetry.mobileJitter ?? 0}ms</strong> • Dropped{' '}
                    <strong>{hubTelemetry.dropped}</strong>
                  </span>
                )}
              </div>
            )}
          </div>
        </>
      )}

      {/* Always show live hardware cards underneath in Inspector tab, or compact below Pitch */}
      <div style={{ marginTop: 18 }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginBottom: 8 }}>
          <Gamepad2 size={18} color="#60a5fa" />
          <h2 style={{ fontSize: '0.98rem' }}>
            Live Windows Gamepad API Inspector ({livePads.length} / 4 detected)
          </h2>
        </div>

        {livePads.length === 0 ? (
          <div className="empty-arena-hint">
            Press any button (e.g., <strong>✕ / A</strong>) on your connected PS4 controller or Phone Pad to wake the Windows Gamepad API.
          </div>
        ) : (
          <div className="inspector-grid">
            {livePads.map((pad) => {
              const color = PLAYER_COLORS[pad.index % 4];
              return (
                <div key={pad.index} className="pad-card">
                  <div className="pad-card-top" style={{ background: color, boxShadow: `0 0 14px ${color}` }} />
                  <div className="pad-card-head">
                    <strong style={{ color }}>Player {pad.index + 1} (Index #{pad.index})</strong>
                    <button
                      className="btn"
                      style={{ padding: '4px 10px', fontSize: '0.72rem' }}
                      onClick={() => triggerPadRumble(pad.index, 0.85, 0.85, 300)}
                    >
                      <Zap size={12} /> Test Rumble
                    </button>
                  </div>
                  <div className="pad-id" title={pad.id}>{pad.id}</div>

                  <div className="sticks-row">
                    <div className="stick-viz">
                      <div className="stick-ring">
                        <div
                          className="stick-dot"
                          style={{
                            background: color,
                            boxShadow: `0 0 10px ${color}`,
                            transform: `translate(${pad.lx * 30}px, ${pad.ly * 30}px)`,
                          }}
                        />
                      </div>
                      <span>L ({pad.lx.toFixed(2)}, {pad.ly.toFixed(2)})</span>
                    </div>

                    <div className="stick-viz">
                      <div className="stick-ring">
                        <div
                          className="stick-dot"
                          style={{
                            background: color,
                            boxShadow: `0 0 10px ${color}`,
                            transform: `translate(${pad.rx * 30}px, ${pad.ry * 30}px)`,
                          }}
                        />
                      </div>
                      <span>R ({pad.rx.toFixed(2)}, {pad.ry.toFixed(2)})</span>
                    </div>
                  </div>

                  <div className="triggers-row">
                    <div className="trig-bar">
                      <div className="trig-fill" style={{ width: `${Math.round(pad.lt * 100)}%`, background: color }} />
                      <span style={{ position: 'relative' }}>L2/LT {Math.round(pad.lt * 100)}%</span>
                    </div>
                    <div className="trig-bar">
                      <div className="trig-fill" style={{ width: `${Math.round(pad.rt * 100)}%`, background: color }} />
                      <span style={{ position: 'relative' }}>R2/RT {Math.round(pad.rt * 100)}%</span>
                    </div>
                  </div>

                  <div className="btn-matrix">
                    {BUTTON_NAMES.map((label, bi) => (
                      <span
                        key={bi}
                        className={`b-chip ${pad.buttons[bi] ? 'on' : ''}`}
                        style={pad.buttons[bi] ? { background: color } : undefined}
                      >
                        {label}
                      </span>
                    ))}
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>
    </div>
  );
}
