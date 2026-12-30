export type HapticStrength = 'light' | 'medium' | 'strong' | 'max';

const STRENGTH_MULT: Record<HapticStrength, number> = {
  light: 0.65,
  medium: 1.0,
  strong: 1.45,
  max: 1.9,
};

/**
 * Rich tactile & dual-motor PWM haptic synthesizer for Android mobile gamepads.
 * Differentiates triggers, bumpers, face buttons, stick outer-rim ticks, and
 * continuous DualShock/Xbox small (high-freq) + large (heavy) game rumble motors.
 */
export class MobileHapticEngine {
  public touchEnabled = true;
  public rimTickEnabled = true;
  public gameRumbleEnabled = true;
  public strength: HapticStrength = 'strong';

  private smallMotor = 0;
  private largeMotor = 0;
  private rumbleTimer: number | null = null;
  private lastMotorUpdate = 0;
  private lastTouchHapticAt = 0;
  private audioCtx: AudioContext | null = null;

  private canVibrate(): boolean {
    return typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function';
  }

  /** Ultra-light 8ms WebAudio tactile micro-click fallback for iOS Safari (which blocks navigator.vibrate) */
  private playIosAudioTick(freq = 220, durationMs = 8, volume = 0.035) {
    if (!this.touchEnabled || typeof window === 'undefined') return;
    try {
      const Ctx = window.AudioContext || (window as any).webkitAudioContext;
      if (!Ctx) return;
      if (!this.audioCtx) this.audioCtx = new Ctx();
      if (this.audioCtx.state === 'suspended') {
        this.audioCtx.resume().catch(() => {});
      }
      const now = this.audioCtx.currentTime;
      const osc = this.audioCtx.createOscillator();
      const gain = this.audioCtx.createGain();
      osc.type = 'triangle';
      osc.frequency.setValueAtTime(freq, now);
      gain.gain.setValueAtTime(volume, now);
      gain.gain.exponentialRampToValueAtTime(0.0001, now + durationMs / 1000);
      osc.connect(gain);
      gain.connect(this.audioCtx.destination);
      osc.start(now);
      osc.stop(now + durationMs / 1000);
    } catch {}
  }

  private scaleMs(ms: number, min = 6, max = 65): number {
    return Math.min(max, Math.max(min, Math.round(ms * STRENGTH_MULT[this.strength])));
  }

  private isGameRumblingNow(): boolean {
    return (
      this.gameRumbleEnabled &&
      (this.smallMotor > 16 || this.largeMotor > 16) &&
      performance.now() - this.lastMotorUpdate < 1600
    );
  }

  private fireTouchPattern(pattern: number | number[], iosFreq = 220) {
    if (!this.touchEnabled) return;
    const now = performance.now();
    if (now - this.lastTouchHapticAt < 22) return;
    this.lastTouchHapticAt = now;

    if (!this.canVibrate()) {
      this.playIosAudioTick(iosFreq, 8, 0.03);
      return;
    }
    // Never interrupt heavy game rumble with minor touch clicks
    if (this.isGameRumblingNow()) return;

    try {
      navigator.vibrate(pattern);
    } catch {}
  }

  public faceDown() {
    this.fireTouchPattern(this.scaleMs(15, 8, 34), 260);
  }

  public faceUp() {
    this.fireTouchPattern(this.scaleMs(7, 5, 14), 190);
  }

  public bumperDown() {
    this.fireTouchPattern(this.scaleMs(18, 10, 38), 300);
  }

  /** Two-stage trigger actuation feels like a mechanical L2/R2 pull */
  public triggerDown() {
    const a = this.scaleMs(20, 12, 40);
    const b = this.scaleMs(10, 6, 22);
    this.fireTouchPattern([a, 10, b], 160);
  }

  public triggerUp() {
    this.fireTouchPattern(this.scaleMs(9, 6, 18), 140);
  }

  /** Subtle crisp tick when thumb reaches the outer 96% rim of an analog stick */
  public stickRimTick() {
    if (!this.rimTickEnabled) return;
    this.fireTouchPattern(this.scaleMs(9, 6, 18), 340);
  }

  /** Updates live ViGEmBus Xbox/DS4 rumble motors (0..255 each) using PWM duty-cycle modulation */
  public setGameMotors(small: number, large: number) {
    this.smallMotor = small;
    this.largeMotor = large;
    this.lastMotorUpdate = performance.now();

    if (!this.gameRumbleEnabled || !this.canVibrate()) {
      this.stopRumbleLoop();
      return;
    }

    if (small <= 16 && large <= 16) {
      this.stopRumbleLoop();
      try {
        navigator.vibrate(0); // Immediate crisp stop!
      } catch {}
      return;
    }

    if (this.rumbleTimer === null) {
      this.pulseGameRumble();
      this.rumbleTimer = window.setInterval(() => this.pulseGameRumble(), 64);
    }
  }

  private pulseGameRumble() {
    if (!this.canVibrate() || !this.gameRumbleEnabled) {
      this.stopRumbleLoop();
      return;
    }

    // Safety cutoff if game stopped sending motor updates for >1.6s
    if (performance.now() - this.lastMotorUpdate > 1600 || (this.smallMotor <= 16 && this.largeMotor <= 16)) {
      this.stopRumbleLoop();
      try { navigator.vibrate(0); } catch {}
      return;
    }

    const mult = STRENGTH_MULT[this.strength];
    const sNorm = Math.min(1, (this.smallMotor / 255) * mult);
    const lNorm = Math.min(1, (this.largeMotor / 255) * mult);

    try {
      if (lNorm > 0.18 && sNorm > 0.18) {
        // Dual-motor rich blend: heavy bass pulse + crisp high-frequency texture
        const heavy = Math.min(54, Math.max(16, Math.round(lNorm * 42)));
        const crisp = Math.min(22, Math.max(8, Math.round(sNorm * 16)));
        navigator.vibrate([heavy, 8, crisp]);
      } else if (lNorm >= sNorm) {
        // Large motor: deep sustained PWM rumble
        const onMs = Math.min(62, Math.max(18, Math.round(lNorm * 56)));
        navigator.vibrate(onMs);
      } else {
        // Small motor: crisp staccato texture (passes / dribbles / footsteps)
        const pulse = Math.min(22, Math.max(8, Math.round(sNorm * 16)));
        const gap = Math.max(10, 24 - pulse);
        navigator.vibrate([pulse, gap, pulse]);
      }
    } catch {}
  }

  /** Plays a punchy 3-stage showcase pattern so user can feel their chosen strength setting */
  public testShowcase() {
    if (!this.canVibrate()) return;
    const s = this.scaleMs(14, 8, 28);
    const m = this.scaleMs(26, 14, 48);
    const h = this.scaleMs(55, 28, 95);
    try {
      navigator.vibrate([s, 35, m, 40, h, 35, s, 25, s]);
    } catch {}
  }

  public stopRumbleLoop() {
    if (this.rumbleTimer !== null) {
      clearInterval(this.rumbleTimer);
      this.rumbleTimer = null;
    }
  }

  public dispose() {
    this.stopRumbleLoop();
    try { if (this.canVibrate()) navigator.vibrate(0); } catch {}
  }
}
