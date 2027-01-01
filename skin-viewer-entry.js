import { SkinViewer, OrbitControls } from 'skinview3d';
export function createViewer(canvas, data, slim) {
  const viewer = new SkinViewer({ canvas, width: 320, height: 360 });
  viewer.loadSkin(data, { model: slim ? 'slim' : 'default' });
  viewer.controls.enableRotate = true;
  viewer.controls.enableZoom = true;
  viewer.controls.enablePan = false;
  viewer.zoom = 0.8;
  return viewer;
}
