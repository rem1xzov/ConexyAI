/** Mirror the server gate for the entry point; the API still enforces entitlement. */
export function hasPodsEntitlement(tier: string | null | undefined): boolean {
  const value = tier?.trim().toLowerCase();
  // Older server builds still call the same paid tier ProMax.
  return value === 'max' || value === 'promax' || value === 'ultra' || value === 'admin';
}
