import { mount } from 'svelte';
import Authentication from './Authentication.svelte';
import { ignoreClicksThatSelectText, keepFieldTextInPlace } from './lib/text-selection';
import '@fontsource-variable/inter/wght.css';
// File type labels only, so just the one weight in Latin.
import '@fontsource/barlow-condensed/latin-600.css';
import './themes.css';
import './ui.css';
import './app.css';
// Nothing in a browser.
import './domains/desktop/shell.svelte';

// The browser chrome of an installed app matches the configured theme and scheme.
const themeColor = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]');
const syncThemeColor = () => { if (themeColor) themeColor.content = getComputedStyle(document.body).backgroundColor; };
syncThemeColor();
matchMedia('(prefers-color-scheme: dark)').addEventListener('change', syncThemeColor);

const target = document.getElementById('app');
if (!target) throw new Error('Missing #app mount point');

ignoreClicksThatSelectText(window);
keepFieldTextInPlace(window);
mount(Authentication, { target });
