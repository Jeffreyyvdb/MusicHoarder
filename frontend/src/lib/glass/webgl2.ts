let works: boolean | undefined;

/** Whether a WebGL2 context starts here (a blocklisted GPU has the API and no context). Asked once. */
export function webgl2Works(): boolean {
  if (works === undefined) {
    const gl = document.createElement('canvas').getContext('webgl2');
    gl?.getExtension('WEBGL_lose_context')?.loseContext();
    works = gl !== null;
  }
  return works;
}
