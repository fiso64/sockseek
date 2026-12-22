<script lang="ts">
  import { anchoredMenu, menuDismiss, menuKeys } from '../lib/anchored-menu';
  import { closeMenu, contextEntries, menu, showMenu } from '../lib/menu.svelte';
  import MenuItems from './MenuItems.svelte';

  // Mounted once. It shows the app's free-standing menu and opens it as a context menu
  // for whatever element declared one (`use:contextMenu`).

  const LONG_PRESS_MS = 500;
  const MOVED_PX = 10;
  let panel = $state<HTMLDivElement>();
  let press: { timer: ReturnType<typeof setTimeout>; x: number; y: number } | undefined;

  function open(target: EventTarget | null, x: number, y: number): boolean {
    const found = contextEntries(target);
    if (!found) return false;
    // The Menu key reports no pointer: the menu then opens on the element itself.
    const box = found.owner.getBoundingClientRect();
    const pointed = x >= box.left && x <= box.right && y >= box.top && y <= box.bottom;
    showMenu(found.entries, pointed ? { x, y } : { x: box.left + 12, y: box.bottom });
    return true;
  }

  // Whether a menu was open when the press now being handled began: the press itself closes it.
  let pressedOnOpenMenu = false;

  function contextmenu(event: MouseEvent): void {
    endPress();
    // A second right-click puts the menu away, wherever it lands; it takes another to open one.
    if (pressedOnOpenMenu) {
      pressedOnOpenMenu = false;
      closeMenu();
      event.preventDefault();
      return;
    }
    // Shift asks for the browser's own menu, as it does in Firefox.
    if (event.shiftKey && event.button === 2) return;
    if (open(event.target, event.clientX, event.clientY)) event.preventDefault();
  }

  // Touch screens: not every browser turns a long press into `contextmenu`.
  function pointerdown(event: PointerEvent): void {
    endPress();
    pressedOnOpenMenu = menu.shown !== null;
    // The press that puts the menu away does nothing else: what lies under it may act on a
    // single click. A press on the element the menu was opened from is its own way to close it.
    const inside = (element: Element | null | undefined) => Boolean(element && event.target instanceof Node && element.contains(event.target));
    if (menu.shown && event.button === 0 && !inside(panel) && !inside(menu.shown.trigger)) {
      closeMenu();
      swallowPress();
      return;
    }
    if (event.pointerType !== 'touch' || !event.isPrimary) return;
    const { target, clientX: x, clientY: y } = event;
    press = { x, y, timer: setTimeout(() => {
      press = undefined;
      // The finger lifting must not also activate the row.
      if (open(target, x, y)) swallowClick();
    }, LONG_PRESS_MS) };
  }
  /** The click that ends the press under way is not delivered; the next press starts afresh. */
  function swallowClick(): void {
    addEventListener('click', swallow, { capture: true, once: true });
    addEventListener('pointerdown', () => removeEventListener('click', swallow, { capture: true }), { capture: true, once: true });
  }
  /** Nor is the press itself, which would move the focus or start a selection. */
  function swallowPress(): void {
    addEventListener('mousedown', swallow, { capture: true, once: true });
    swallowClick();
  }
  function swallow(event: Event): void {
    event.preventDefault();
    event.stopPropagation();
  }
  function pointermove(event: PointerEvent): void {
    if (press && Math.hypot(event.clientX - press.x, event.clientY - press.y) > MOVED_PX) endPress();
  }
  function endPress(): void {
    clearTimeout(press?.timer);
    press = undefined;
  }

  // The element a menu was opened from says so while it is open.
  $effect(() => {
    const trigger = menu.shown?.trigger;
    if (!trigger) return;
    trigger.setAttribute('aria-expanded', 'true');
    return () => trigger.removeAttribute('aria-expanded');
  });
</script>

<svelte:window oncontextmenu={contextmenu} onpointerdowncapture={pointerdown} onpointermove={pointermove}
  onpointerup={endPress} onpointercancel={endPress} onscrollcapture={endPress} />

{#if menu.shown}
  {#key menu.shown}
    <div bind:this={panel} class="popover-panel row-menu context-menu" role="menu" data-testid="context-menu"
      style:min-width={menu.shown.fill && menu.shown.trigger ? `${menu.shown.trigger.offsetWidth}px` : undefined}
      use:anchoredMenu={{ anchor: menu.shown.at, align: 'start', gap: menu.shown.trigger ? 5 : 0 }} use:menuKeys
      use:menuDismiss={{ root: undefined, trigger: menu.shown.trigger, close: closeMenu }}>
      <MenuItems entries={menu.shown.entries} close={() => closeMenu()} />
    </div>
  {/key}
{/if}
