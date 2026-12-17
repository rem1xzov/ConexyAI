// 0–143 are the original avatar IDs. New looks use a disjoint range so the
// existing persisted avatar number can round-trip without a database migration.
export const LEGACY_AVATAR_COUNT = 144;
export const POD_AVATAR_AXES = {
  body: ['orb', 'capsule', 'bean'],
  finish: ['violet', 'ocean', 'moss', 'peach', 'graphite', 'ice'],
  eyewear: ['none', 'shades', 'visor', 'round'],
  headwear: ['none', 'antenna', 'headphones', 'star'],
} as const;
export type AvatarAxis = keyof typeof POD_AVATAR_AXES;
export type PodAvatarLook = Record<AvatarAxis, number>;
const axes = Object.keys(POD_AVATAR_AXES) as AvatarAxis[];
export const POD_AVATAR_LIMIT = axes.reduce((count, axis) => count * POD_AVATAR_AXES[axis].length, 1)
  + LEGACY_AVATAR_COUNT;

export function packPodAvatar(look: PodAvatarLook): number {
  let index = 0;
  let unit = 1;
  for (const axis of axes) {
    index += look[axis] * unit;
    unit *= POD_AVATAR_AXES[axis].length;
  }
  return LEGACY_AVATAR_COUNT + index;
}

export function unpackPodAvatar(value: number): PodAvatarLook | null {
  if (!Number.isInteger(value) || value < LEGACY_AVATAR_COUNT || value >= POD_AVATAR_LIMIT) return null;
  let index = value - LEGACY_AVATAR_COUNT;
  const look = {} as PodAvatarLook;
  for (const axis of axes) {
    const count = POD_AVATAR_AXES[axis].length;
    look[axis] = index % count;
    index = Math.floor(index / count);
  }
  return look;
}

// The product mark is the undecorated white desktop-island companion. White retains the old Ice slot.
export const DEFAULT_POD_AVATAR = packPodAvatar({ body: 0, finish: 5, eyewear: 0, headwear: 0 });
