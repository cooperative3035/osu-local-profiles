import { difficultyBadge } from './beatmapsets.js';

/** osu!standard provides separate aim and speed difficulty ratings. */
export function scoreStarBadge(rating, score, nomod = false) {
  const badge = difficultyBadge(rating);
  if (!Number.isSafeInteger(score?.id) || score.mode !== 0) return badge;
  return `<span class="star-breakdown-trigger" tabindex="0" data-star-score="${score.id}"${nomod ? ' data-star-nomod="1"' : ''}>${badge}</span>`;
}
