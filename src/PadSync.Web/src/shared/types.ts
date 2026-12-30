export type ControllerKind = 'PhysicalDs4' | 'PhysicalXInput' | 'MobileVirtual';
export type VirtualTargetMode = 'Xbox360' | 'DualShock4';
export type ConnectionTransport = 'Usb' | 'Bluetooth' | 'WiFi' | 'Virtual' | 'Unknown';

export interface ControllerSlotDto {
  id: string;
  slotNumber: number;
  name: string;
  kind: ControllerKind;
  transport: ConnectionTransport;
  isConnected: boolean;
  isDualSense: boolean;
  isClone: boolean;
  cloneCompatMode: boolean;
  batteryPercent: number | null;
  isCharging: boolean;
  pingMs: number | null;
  jitterMs: number | null;
  pingHistory: number[];
  droppedPackets: number;
  inputHz: number | null;
  usesWebRtcUdp: boolean;
  colorHex: string;
  isManualColor: boolean;
  gameColorHex: string | null;
  rumbleSmall: number;
  rumbleLarge: number;
  virtualTarget: VirtualTargetMode | null;
  physicalXInputBridge: boolean;
  devicePath: string | null;
  bluetoothAddress: string | null;
  clientIp: string | null;
  mobileSkin: string;
  connectedAt: string;
}

export interface GameProfile {
  id: string;
  name: string;
  description: string;
  platformTag: string;
  mobileVirtualTarget: VirtualTargetMode;
  physicalDs4NativePassthrough: boolean;
  syncPhysicalDs4Lightbars: boolean;
  syncGameLightbarToMobile: boolean;
  lowBatteryPulse: boolean;
  defaultMobileSkin: string;
  slotColors: string[];
}

export interface SystemStatusDto {
  viGEmAvailable: boolean;
  viGEmError: string | null;
  bluetoothRadioAvailable: boolean;
  autoRepairWatcherEnabled: boolean;
  fastBlinkWatcherActive: boolean;
  scanModeActive: boolean;
  scanSecondsRemaining: number;
  scanStatusMessage: string | null;
  autoLightbarSyncEnabled: boolean;
  autoProfileMode: boolean;
  autoGameModeOnLaunch: boolean;
  detectedGameName: string | null;
  gameModeEnabled: boolean;
  zeroOutputBtMode: boolean;
  audioChimesEnabled: boolean;
  windowsNotificationsEnabled: boolean;
  adbInstalled: boolean;
  highResTimerActive: boolean;
  prePluggedMobileSlots: number;
  btPollIntervalMs: number;
  effectiveBtPollMs: number;
  bluetoothHealth: BluetoothHealthDto;
  physicalCount: number;
  mobileCount: number;
  maxSlots: number;
  lanUrl: string;
  padUrl: string;
  sessionPin: string;
  qrVersion: number;
  pinRequired: boolean;
  slotsLocked: boolean;
  hostIp: string;
  port: number;
}

export interface BluetoothDeviceDto {
  address: string;
  name: string;
  isConnected: boolean;
  isRemembered: boolean;
  isAuthenticated: boolean;
  isDs4Candidate: boolean;
  isStaleZombie: boolean;
  classOfDevice: number;
  lastSeen: string | null;
}

export interface BluetoothHealthDto {
  rating: 'Optimal' | 'Moderate' | 'Congested' | 'Idle' | string;
  connectedBtCount: number;
  wiredUsbCount: number;
  effectivePollHz: number;
  staleGhostCount: number;
  advice: string;
}

export interface HubLogEntry {
  timestamp: string;
  level: string;
  category: string;
  message: string;
}

export interface HubStateSnapshot {
  activeProfileId: string;
  profiles: GameProfile[];
  slots: ControllerSlotDto[];
  system: SystemStatusDto;
  bluetoothDevices: BluetoothDeviceDto[];
  recentLogs: HubLogEntry[];
}

export const PAD_BUTTON = {
  SOUTH: 1 << 0,       // Cross / A
  EAST: 1 << 1,        // Circle / B
  WEST: 1 << 2,        // Square / X
  NORTH: 1 << 3,       // Triangle / Y
  L1: 1 << 4,
  R1: 1 << 5,
  L3: 1 << 6,
  R3: 1 << 7,
  SELECT: 1 << 8,      // Share / Back
  START: 1 << 9,       // Options / Start
  GUIDE: 1 << 10,      // PS / Guide
  DPAD_UP: 1 << 11,
  DPAD_DOWN: 1 << 12,
  DPAD_LEFT: 1 << 13,
  DPAD_RIGHT: 1 << 14,
  TOUCHPAD: 1 << 15,
} as const;

export const PS4_SWATCHES = [
  { name: 'PS Blue (P1)', hex: '#0044FF' },
  { name: 'PS Red (P2)', hex: '#FF0000' },
  { name: 'PS Green (P3)', hex: '#00E600' },
  { name: 'PS Pink (P4)', hex: '#FF00CC' },
  { name: 'Cyan', hex: '#00E5FF' },
  { name: 'Orange', hex: '#FF6E00' },
  { name: 'Yellow', hex: '#FFD200' },
  { name: 'Ice White', hex: '#F0F4FF' },
];
