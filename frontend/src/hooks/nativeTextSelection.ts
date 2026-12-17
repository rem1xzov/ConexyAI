/** The native range may survive touchend while the system copy menu is still open. */
export function hasSelectionInside(element: Element | null): boolean {
  if (!element) return false;
  const selection = document.getSelection();
  return !!selection && !selection.isCollapsed &&
    (element.contains(selection.anchorNode) || element.contains(selection.focusNode));
}
