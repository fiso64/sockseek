import type { Schema } from '../api/types';
import type { LiveConnectionStatus } from '../api/live';

export function humanizeStateValue(value: string): string {
  const normalized = value
    .replace(/[_-]+/g, ' ')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .replace(/\s+/g, ' ')
    .trim();
  return normalized ? normalized[0]!.toUpperCase() + normalized.slice(1) : normalized;
}

const soulseekSteps = [
  ['LoggedIn', 'Logged in'], ['LoggingIn', 'Logging in'], ['Disconnecting', 'Disconnecting'],
  ['Connected', 'Connected'], ['Connecting', 'Connecting'],
] as const;

export function soulseekStatusLabel(
  status: Schema<'SoulseekClientStatusDto'> | null | undefined,
  connection: LiveConnectionStatus,
): string {
  if (connection === 'connecting' || connection === 'reconnecting') return humanizeStateValue(connection);
  if (connection !== 'connected') return 'Unavailable';
  if (!status) return 'Connecting';
  if (status.loggedOut) return 'Logged out';
  if (status.loginFailed) return 'Login failed';
  const flags = new Set(status.flags.length ? status.flags : status.state.split(',').map((part) => part.trim()));
  // The client's state is a set of flags; the furthest step along names it.
  const step = soulseekSteps.find(([flag]) => flags.has(flag));
  return step ? step[1] : 'Disconnected';
}

const countFormatter = new Intl.NumberFormat();

export function formatCount(value: number | null | undefined): string {
  return countFormatter.format(Number(value ?? 0));
}

export function formatCountWithNoun(value: number | null | undefined, singular: string, plural = `${singular}s`): string {
  return `${formatCount(value)} ${value === 1 ? singular : plural}`;
}

export function formatBytes(value: number | null | undefined): string {
  const bytes = Number(value ?? 0);
  if (bytes >= 1_000_000_000_000) return `${(bytes / 1_000_000_000_000).toFixed(2)} TB`;
  if (bytes >= 1_000_000_000) return `${(bytes / 1_000_000_000).toFixed(2)} GB`;
  if (bytes >= 1_000_000) return `${(bytes / 1_000_000).toFixed(bytes >= 100_000_000 ? 0 : 1)} MB`;
  if (bytes >= 1_000) return `${(bytes / 1_000).toFixed(1)} KB`;
  return `${bytes} B`;
}

export function formatSpeed(value: number | null | undefined): string | null {
  if (value === null || value === undefined) return null;
  let speed = Number(value);
  if (!Number.isFinite(speed) || speed <= 0) return null;
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let unit = 0;
  while (speed >= 1000 && unit < units.length - 1) {
    speed /= 1000;
    unit += 1;
  }
  const digits = speed >= 100 || unit === 0 ? 0 : speed >= 10 ? 1 : 2;
  return `${speed.toFixed(digits)} ${units[unit]}/s`;
}
