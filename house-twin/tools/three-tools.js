// What the build tools need from three.js and the page doesn't: the .glb exporter (shot.py) and a plain viewer to check
// the result in (check_glb.py). `npm run build` bundles it into vendor/three-tools.min.js.
export { Color, DirectionalLight, HemisphereLight, PerspectiveCamera, Scene, WebGLRenderer } from 'three';
export { GLTFExporter } from 'three/addons/exporters/GLTFExporter.js';
export { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
