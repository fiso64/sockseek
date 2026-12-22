import { h } from 'vue'
import DefaultTheme from 'vitepress/theme'
import StaleLink from './StaleLink.vue'

// The default theme, with an explanation for links that no longer lead where they did.
export default {
  extends: DefaultTheme,
  Layout: () => h(DefaultTheme.Layout, null, {
    'not-found': () => h(StaleLink, { missing: 'page' }),
    'doc-before': () => h(StaleLink, { missing: 'section' }),
  }),
}
