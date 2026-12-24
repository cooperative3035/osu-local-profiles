export interface ChartPoint {
  at: number;
  x: number;
  y: number;
  title: string;
  sub: string;
}

export function rankChart(
  input: { at: number; rank: number }[],
  options?: { startAt?: number | null; endAt?: number | null },
): string;

export function chartPointAt(points: ChartPoint[], days: number[] | null | undefined, fraction: number): ChartPoint;
