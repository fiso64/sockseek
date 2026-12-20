import { MediaQuery } from 'svelte/reactivity';

/** Whether the phone layout applies: the one breakpoint the stylesheets use. */
export const phoneLayout = new MediaQuery('max-width: 640px');

/** Whether a page has room for a settings panel beside its content. */
export const dockedPanels = new MediaQuery('min-width: 1360px');
