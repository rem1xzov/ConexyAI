export interface ReleasePod {
  id: string;
  name: string;
  avatar: number;
  repo: string;
  workflow: string;
  minutes: number;
  next: string | null;
  runs: { id: string; created: string; manual: boolean; state: string; events: string[]; delivery: string | null }[];
}
