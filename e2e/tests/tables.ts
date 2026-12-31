import type { Page } from '@playwright/test';

// Whether the pages' tables fit a normal 1280-pixel window: used by tables-fit.spec.ts, and by the pages whose tables only
// show after a click (Worlds' contracts).

/** Every scroll box on the page that is wider than it is shown, and every table button that sticks out of its table. */
export async function overflows(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const found: string[] = [];
    for (const box of Array.from(document.querySelectorAll<HTMLElement>('main .overflow-x-auto'))) {
      if (box.scrollWidth > box.clientWidth + 1) {
        const table = box.querySelector('table');
        found.push(`scrolls sideways (${box.scrollWidth} > ${box.clientWidth}): ${table?.getAttribute('aria-label') ?? table?.closest('section')?.getAttribute('aria-label') ?? 'a table'}`);
      }
    }
    for (const table of Array.from(document.querySelectorAll<HTMLTableElement>('main table'))) {
      const edge = table.getBoundingClientRect().right;
      for (const b of Array.from(table.querySelectorAll<HTMLElement>('button, a.btn'))) {
        const r = b.getBoundingClientRect();
        if (r.width > 0 && r.right > edge + 1) found.push(`cut off: ${b.getAttribute('aria-label') ?? b.textContent?.trim()}`);
      }
    }
    return found;
  });
}
