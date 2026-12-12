/**
 * Markup without its HTML comments, for comparing a page's markup with a baseline: the theme adds
 * Svelte's empty comment anchors and nothing else. Removed until none is left, since taking one out
 * can join the text around it into another.
 */
export function withoutComments(html: string): string {
  for (;;) {
    const next = html.replace(/<!--[\s\S]*?-->/g, '');
    if (next === html) return html;
    html = next;
  }
}
