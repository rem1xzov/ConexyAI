export interface ReleasePod {
  id: string;
  name: string;
  avatar: number;
  lastMessage?: { state: string; created: string; kind: string };
  nextReminder?: string;
  backgroundPaused: boolean;
  repo: string;
  workflow: string;
  minutes: number;
  next: string | null;
  runs: {
    id: string;
    created: string;
    manual: boolean;
    state: string;
    events: string[];
    delivery: string | null;
  }[];
}
export interface PodMessage {
  callId?: string;
  finished?: string;
  id: string;
  request: string;
  kind: string;
  prompt: string;
  answer?: string;
  state: string;
  created: string;
  fileName?: string;
  mime?: string;
  transcript?: string;
  grantId?: string | null;
  delivery?: string;
}
export interface PodSchedule {
  id: string;
  prompt: string;
  next: string;
  minutes: number;
  zone: string;
  grantId?: string;
  paused: boolean;
}
export interface PodConversation {
  pod: { instructions: string; memory: string; memoryOff: boolean; backgroundPaused: boolean };
  messages: PodMessage[];
  schedules: PodSchedule[];
  grants: { id: string; account: string; resource: string; source: string }[];
}
