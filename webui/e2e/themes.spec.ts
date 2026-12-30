import { expect, test } from '@playwright/test';

/* The colors in themes.css stay readable in every theme, light and dark. Needs no daemon: the browser
   resolves the tokens. A theme that fails names the pair and the contrast it has. */
test('text and surfaces keep enough contrast in every theme', async ({ page }) => {
  await page.setContent('<i id="probe"></i>');
  await page.addStyleTag({ path: 'src/themes.css' });
  expect(await page.evaluate(() => {
    const cards = ['surface', 'surface-subtle', 'surface-raised', 'surface-dim'];
    const text: [string[], string[]][] = [
      [['text', 'muted', 'faint'], ['bg', 'well', ...cards]],
      [['accent', 'accent-text', 'success', 'warning', 'danger', 'status-active', 'status-complete', 'status-failed', 'status-partial'], ['bg', ...cards]],
      [['format-flac', 'format-lossless', 'format-mp3', 'format-aac', 'format-vorbis'], cards],
    ];
    const root = document.documentElement, probe = document.getElementById('probe')!;
    const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true })!;
    const luminance = (color: string) => {
      canvas.fillStyle = color;
      canvas.fillRect(0, 0, 1, 1);
      const [r, g, b] = [...canvas.getImageData(0, 0, 1, 1).data].map(value => value / 255)
        .map(value => value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4) as [number, number, number];
      return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    };
    const token = (name: string) => { probe.style.color = `var(--${name})`; return luminance(getComputedStyle(probe).color); };
    // A painted header, panel or sidebar is a gradient: its text must do on each of its colors.
    const gradient = (name: string) => { probe.style.background = `var(--${name})`; return (getComputedStyle(probe).backgroundImage.match(/\w+\([^()]*\)/g) ?? []).map(luminance); };
    const contrast = (a: number, b: number) => (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
    const failures: string[] = [];
    for (const theme of ['flat', 'soft', '2009']) for (const scheme of ['light', 'dark']) {
      root.dataset.theme = theme;
      root.style.colorScheme = scheme;
      const check = (pair: string, a: number, b: number, least: number) => {
        if (contrast(a, b) < least) failures.push(`${theme} ${scheme}: ${pair} is ${contrast(a, b).toFixed(2)}, needs ${least}`);
      };
      for (const [names, surfaces] of text) for (const name of names) for (const surface of surfaces) check(`${name} on ${surface}`, token(name), token(surface), 4.5);
      for (const name of ['text', 'muted']) for (const surface of ['header-background', 'panel-background', 'sidebar-background'])
        for (const color of gradient(surface)) check(`${name} on ${surface}`, token(name), color, 4.5);
      for (const fill of ['accent-fill', 'danger-fill']) check(`white on ${fill}`, 1, token(fill), 4.5);
      check('muted beside faint', token('muted'), token('faint'), 1.25);
      // Near-whites blend sooner than near-blacks.
      const [card, line, hover] = scheme === 'light' ? [1.12, 1.3, 1.07] : [1.05, 1.2, 1.04];
      check('surface on bg', token('surface'), token('bg'), card!);
      check('border on surface', token('border'), token('surface'), line!);
      check('surface-subtle on surface', token('surface-subtle'), token('surface'), hover!);
    }
    return failures;
  })).toEqual([]);
});
