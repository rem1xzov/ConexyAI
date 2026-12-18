import type { TaskAttachment } from '../types/api';

// A draft image's temporary URL belongs to InputBar, not the request or saved transcript.
// The same in-memory attachment object can use it in the first outgoing frame.
const urls = new WeakMap<TaskAttachment, string>();

export function rememberDraftAttachmentPreview(attachment: TaskAttachment, url: string): void {
  if (attachment.contentType.toLowerCase().startsWith('image/') && url.startsWith('blob:')) {
    urls.set(attachment, url);
  }
}

export function draftAttachmentPreview(attachment: TaskAttachment): string | undefined {
  return urls.get(attachment);
}
