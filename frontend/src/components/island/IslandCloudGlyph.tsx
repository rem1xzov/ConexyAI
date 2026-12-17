// Canonical Conexy Island glyph. Keep the same static drawing in Island and Pods
// so accessories, color and motion never redefine the mascot's silhouette.
export const ISLAND_CLOUD_VIEWBOX = '0 0 64 64';

export function IslandCloudBody() {
  return (
    <>
      <ellipse cx="22" cy="30" rx="9" ry="9" />
      <ellipse cx="32" cy="24" rx="12" ry="12" />
      <ellipse cx="42" cy="30" rx="9" ry="9" />
      <ellipse cx="32" cy="36" rx="20" ry="8" />
    </>
  );
}

export function IslandCloudEyes() {
  return (
    <>
      <rect x="24" y="27" width="6" height="11" rx="3" />
      <rect x="34" y="27" width="6" height="11" rx="3" />
    </>
  );
}
