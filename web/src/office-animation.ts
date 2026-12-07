/**
 * Stepped pixel animation, shared by the canvas and the Node tests.
 *
 * The office never interpolates frame timing: a strip advances at a whole 4-8 frames per
 * second, and `prefers-reduced-motion` freezes every strip on its first frame.
 */

export const MIN_FPS = 4;
export const MAX_FPS = 8;

export type SteppedAnimation = {
  frameCount: number;
  fps: number;
};

export function clampedFps(fps: number): number {
  if (!Number.isFinite(fps)) {
    return MIN_FPS;
  }

  return Math.min(MAX_FPS, Math.max(MIN_FPS, Math.round(fps)));
}

/** Frame index for a stepped strip at `elapsedSeconds`. Reduced motion is always frame 0. */
export function animationFrame(
  animation: SteppedAnimation,
  elapsedSeconds: number,
  reducedMotion: boolean
): number {
  const frameCount = Math.max(1, Math.floor(animation.frameCount));
  if (reducedMotion || frameCount === 1) {
    return 0;
  }

  const fps = clampedFps(animation.fps);
  const ticks = Math.floor(Math.max(0, elapsedSeconds) * fps);
  return ((ticks % frameCount) + frameCount) % frameCount;
}

/** Reads the browser preference; returns false when matchMedia is unavailable. */
export function prefersReducedMotion(): boolean {
  if (typeof window === "undefined" || typeof window.matchMedia !== "function") {
    return false;
  }

  return window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}
