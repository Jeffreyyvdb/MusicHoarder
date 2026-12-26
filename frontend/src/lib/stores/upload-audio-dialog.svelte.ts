/**
 * Shared "Upload audio files" dialog store — owns the open/closed state and any files dropped
 * onto the global drag-and-drop overlay, so `/add` and window-wide drag-and-drop share one
 * lazy-mounted sheet in the `(app)` layout.
 */

export type UploadAudioDialogOptions = {
  /** Files dropped onto the global overlay to queue immediately when the sheet opens. */
  initialFiles?: readonly File[];
};

let isOpen = $state(false);
let pendingFiles = $state<File[]>([]);
let seq = $state(0);

function open(options?: UploadAudioDialogOptions): void {
  if (options?.initialFiles && options.initialFiles.length > 0) {
    pendingFiles = [...pendingFiles, ...options.initialFiles];
    seq += 1;
  }
  isOpen = true;
}

function consumePendingFiles(): File[] {
  if (pendingFiles.length === 0) return [];
  const files = pendingFiles;
  pendingFiles = [];
  return files;
}

function close(): void {
  isOpen = false;
  pendingFiles = [];
}

export const uploadAudioDialog = {
  get isOpen(): boolean {
    return isOpen;
  },
  set isOpen(value: boolean) {
    if (!value) {
      close();
    } else {
      isOpen = true;
    }
  },
  get pendingFiles(): readonly File[] {
    return pendingFiles;
  },
  get seq(): number {
    return seq;
  },
  open,
  consumePendingFiles,
  close
};
