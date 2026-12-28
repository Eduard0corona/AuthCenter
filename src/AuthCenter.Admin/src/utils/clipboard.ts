/** Copies the text of an element. When the browser does not allow it, leaves the text selected, to be copied with the keyboard. */
export async function copyContents(element: HTMLElement): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(element.textContent);
    return true;
  } catch {
    window.getSelection()?.selectAllChildren(element);
    return false;
  }
}
