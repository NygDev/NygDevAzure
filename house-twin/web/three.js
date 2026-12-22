// The parts of three.js the viewer uses. `npm run build` bundles them into vendor/three.min.js, which the page loads as
// the global THREE. Anything new the viewer needs from three has to be listed here first.
export {
  BoxGeometry, BufferAttribute, BufferGeometry, CircleGeometry, Color, CylinderGeometry, DirectionalLight, EdgesGeometry,
  ExtrudeGeometry, Float32BufferAttribute, Fog, Group, HemisphereLight, LineBasicMaterial, LineSegments, MathUtils, Matrix4,
  Mesh, MeshBasicMaterial, MeshStandardMaterial, Path, PerspectiveCamera, Plane, PlaneGeometry, Raycaster, Scene, Shape,
  ShapeUtils, Spherical, SRGBColorSpace, TextureLoader, Vector2, Vector3, WebGLRenderer,
} from 'three';
export { OrbitControls } from 'three/addons/controls/OrbitControls.js';
