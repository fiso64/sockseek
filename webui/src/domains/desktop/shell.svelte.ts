// Sockseek Desktop, when the page is shown in its window: what the app on this computer offers
// beyond the daemon. Absent in a browser. The only place that talks to the app; its side is
// desktop/src/page.rs.
import { nativeMenuServes, type MenuEntry } from '../../lib/menu.svelte';
import { notify } from '../../lib/notifications.svelte';
import { pressed } from '../../lib/shortcuts';

type Shell = { invoke<T>(command: string, args?: Record<string, unknown>): Promise<T> };
const shell = (window as { __TAURI_INTERNALS__?: Shell }).__TAURI_INTERNALS__;

// The app keeps these for this computer; the daemon knows none of them.
export type DesktopOptions = {
  // The server the app shows, or null for the Sockseek it runs on this computer.
  server: string | null;
  autostart: boolean;
  closeToTray: boolean;
  notifyMessages: boolean;
  notifyMentions: boolean;
  notifyWishlists: boolean;
  notifySongs: boolean;
  notifyAlbums: boolean;
  notifyFiles: boolean;
  notifyLists: boolean;
};
export type DesktopSwitch = Exclude<keyof DesktopOptions, 'server'>;

export const desktop = shell ? {
  options: () => shell.invoke<DesktopOptions>('options'),
  setOption: (name: DesktopSwitch, on: boolean) => shell.invoke<DesktopOptions>('set_option', { name, on }),
  chooseConnection: () => shell.invoke<void>('choose_connection'),
  // A folder of this computer from the system's dialog, or null when none was chosen.
  pickFolder: (start?: string) => shell.invoke<string | null>('pick_folder', { start }),
  // A downloaded file in its folder, or a downloaded folder, in the system's file manager.
  showInFolder: (path: string) => shell.invoke<void>('show_in_folder', { path }),
  showLogs: () => shell.invoke<void>('show_logs'),
  // Asks first when transfers would stop.
  quit: () => shell.invoke<void>('quit'),
} : null;

// Whether Sockseek runs on this computer, so that its folders and files are this computer's.
// Settled once: changing the connection loads the page anew.
export const desktopLocal = $state({ yes: false });
void desktop?.options().then(options => { desktopLocal.yes = options.server === null; }, () => {});

// The app shows Sockseek's colours in its window before Sockseek is there, so it is told
// them whenever the theme or scheme changes.
if (shell) {
  const channels = (color: string) => color.match(/\d+/g)?.slice(0, 3).map(Number);
  let told = '';
  const tell = () => {
    const style = getComputedStyle(document.body);
    const [background, text] = [channels(style.backgroundColor), channels(style.color)];
    if (background?.length !== 3 || text?.length !== 3 || told === `${background} ${text}`) return;
    told = `${background} ${text}`;
    void shell.invoke('set_appearance', { background, text }).catch(() => {});
  };
  addEventListener('load', tell);
  new MutationObserver(() => requestAnimationFrame(tell)).observe(document.documentElement, { attributes: true });
  matchMedia('(prefers-color-scheme: dark)').addEventListener('change', tell);
}

// What a browser gives a page and a bare window does not: back and forward (Alt+Left and
// Alt+Right, Command+[ and Command+] on a Mac, and the side buttons of a mouse) and reload.
// And what an app has: quitting from the keyboard.
if (shell) {
  const mac = /Mac/.test(navigator.platform);
  // Where the engine can tell, never back past Sockseek's first page, to the app's own.
  const entry = () => (window as { navigation?: { currentEntry?: { index: number } } }).navigation?.currentEntry?.index;
  const go = (event: Event, back: boolean) => {
    event.preventDefault();
    if (!back) history.forward();
    else if (entry() !== 0) history.back();
  };
  addEventListener('keydown', event => {
    if (pressed(event, 'quit')) { event.preventDefault(); void desktop!.quit(); return; }
    if (pressed(event, 'reload')) { event.preventDefault(); location.reload(); return; }
    const chord = mac ? event.metaKey && !event.altKey && !event.ctrlKey : event.altKey && !event.metaKey && !event.ctrlKey;
    if (!chord || event.shiftKey) return;
    const [back, forward] = mac ? ['BracketLeft', 'BracketRight'] : ['ArrowLeft', 'ArrowRight'];
    if (event.code === back || event.code === forward) go(event, event.code === back);
  });
  addEventListener('mouseup', event => {
    if (event.button === 3 || event.button === 4) go(event, event.button === 3);
  });
  // The engine's menu is a browser's (Back, Reload). It is kept where it serves: on text
  // being written, on selected text, and on links.
  addEventListener('contextmenu', event => {
    if (!nativeMenuServes(event.target)) event.preventDefault();
  });
}

/** A menu line that shows a path of this computer in its file manager: nothing in a browser, or when Sockseek runs elsewhere. */
export function showInFolderEntry(path: string | null | undefined): MenuEntry | false {
  return Boolean(desktop && desktopLocal.yes && path) && {
    label: 'Show in folder',
    onselect: () => void desktop!.showInFolder(path!).catch(cause =>
      notify({ key: 'show-in-folder', tone: 'error', title: 'Could not show the folder', details: [cause instanceof Error ? cause.message : String(cause)] })),
  };
}
