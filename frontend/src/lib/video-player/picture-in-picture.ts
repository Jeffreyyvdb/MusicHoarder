/**
 * Picture-in-picture for a video element: the standard API where the browser has it, WebKit's
 * presentation mode otherwise (Safari on iOS before the standard one, and the app shell's web view).
 */

type WebKitVideo = HTMLVideoElement & {
  webkitSupportsPresentationMode?: (mode: string) => boolean;
  webkitSetPresentationMode?: (mode: string) => void;
  webkitPresentationMode?: string;
};

export function pictureInPictureSupported(video: HTMLVideoElement): boolean {
  const el = video as WebKitVideo;
  return (
    (document.pictureInPictureEnabled && !el.disablePictureInPicture) ||
    el.webkitSupportsPresentationMode?.('picture-in-picture') === true
  );
}

/** Calls `onChange` whenever the element enters or leaves picture-in-picture; returns the unsubscribe. */
export function watchPictureInPicture(
  video: HTMLVideoElement,
  onChange: (active: boolean) => void
): () => void {
  const el = video as WebKitVideo;
  const enter = () => onChange(true);
  const leave = () => onChange(false);
  const webkitChange = () => onChange(el.webkitPresentationMode === 'picture-in-picture');
  el.addEventListener('enterpictureinpicture', enter);
  el.addEventListener('leavepictureinpicture', leave);
  el.addEventListener('webkitpresentationmodechanged', webkitChange);
  return () => {
    el.removeEventListener('enterpictureinpicture', enter);
    el.removeEventListener('leavepictureinpicture', leave);
    el.removeEventListener('webkitpresentationmodechanged', webkitChange);
  };
}

/** Into picture-in-picture, or back out of it. A refusal (no user gesture, a policy) is ignored. */
export async function togglePictureInPicture(video: HTMLVideoElement, active: boolean) {
  const el = video as WebKitVideo;
  try {
    if (active) {
      if (document.pictureInPictureElement) await document.exitPictureInPicture();
      else el.webkitSetPresentationMode?.('inline');
    } else if (document.pictureInPictureEnabled && el.requestPictureInPicture) {
      await el.requestPictureInPicture();
    } else {
      el.webkitSetPresentationMode?.('picture-in-picture');
    }
  } catch {
    // The picture stays where it is.
  }
}
