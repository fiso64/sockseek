import { MediaQuery } from 'svelte/reactivity';

/** Whether the phone layout applies: the one breakpoint the stylesheets use. */
export const phoneLayout = new MediaQuery('max-width: 640px');
