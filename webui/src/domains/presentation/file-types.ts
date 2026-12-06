/** The colour an audio format's label is painted in. */
export type FormatFamily = 'flac' | 'lossless' | 'mp3' | 'aac' | 'vorbis' | 'audio';

const formatFamilies: Record<string, FormatFamily> = {
  FLAC: 'flac',
  WAV: 'lossless', ALAC: 'lossless', APE: 'lossless', AIFF: 'lossless', AIF: 'lossless', WV: 'lossless',
  MP3: 'mp3',
  M4A: 'aac', M4B: 'aac', AAC: 'aac',
  OGG: 'vorbis', OPUS: 'vorbis',
  WMA: 'audio',
};

function normalizeExtension(value: string | null | undefined): string {
  return value?.trim().replace(/^\./, '').toUpperCase() ?? '';
}

export function extension(pathOrFilename: string): string {
  const name = pathOrFilename.split(/[\\/]/).at(-1) ?? pathOrFilename;
  const dot = name.lastIndexOf('.');
  return dot >= 0 ? normalizeExtension(name.slice(dot + 1)) : '';
}

export function resolveFileExtension(extensionHint: string | null | undefined, filename: string | null | undefined): string {
  return normalizeExtension(extensionHint) || extension(filename ?? '');
}

/** A file's extension as a short label, coloured by family for audio formats. */
export interface FileTypeMark { format: string; family?: FormatFamily }

export function fileTypeMark(options: {
  extension?: string | null;
  filename?: string | null;
  hasAudioMetadata?: boolean;
}): FileTypeMark {
  const format = resolveFileExtension(options.extension, options.filename);
  const family = formatFamilies[format] ?? (options.hasAudioMetadata ? 'audio' : undefined);
  return { format, family };
}
