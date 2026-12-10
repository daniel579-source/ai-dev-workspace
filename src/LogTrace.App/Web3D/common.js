// 3D 畫面的共用部分（ADR-0017、ADR-0018）：Layout 回放（playback.js）與 Layout 編輯器（editor.js）共用的繪製。
// 依 C# 傳來的場景資料畫出 Layout；不推導任何狀態、不保存 Layout。
// 座標：Layout 的 (x, y) 對應 three.js 的 (x, z)，高度為 y；單位公尺。
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/OrbitControls.js';
import { CSS2DRenderer, CSS2DObject } from 'three/addons/CSS2DRenderer.js';

export { THREE, CSS2DObject };

const host = window.chrome && window.chrome.webview;
export const post = (msg) => { if (host) host.postMessage(msg); };

window.addEventListener('error', (e) => post({ kind: 'error', message: `網頁錯誤：${e.message}` }));
window.addEventListener('unhandledrejection', (e) => post({ kind: 'error', message: `網頁錯誤：${e.reason}` }));

/** C# 傳來的訊息：handlers[kind](data)。 */
export function listen(handlers) {
  if (!host) return;
  host.addEventListener('message', (ev) => {
    const msg = ev.data;
    try {
      const h = handlers[msg.kind];
      if (h) h(msg.data);
    } catch (err) {
      post({ kind: 'error', message: `3D 畫面處理失敗：${err && err.message ? err.message : err}` });
    }
  });
}

// 圖例的顏色（ADR-0008 第 6 點；異常中、防火門開／關在 3D 改為較深的顏色，ADR-0017 第 11 點）
export const LOOK = {
  unknown: 0xE5E7EB, empty: 0xFFFFFF, occupied: 0xBFDBFE, executing: 0xFDE68A, alarm: 0xFCA5A5,
  auxiliary: 0x94A3B8, doorOpen: 0x86EFAC, doorClosed: 0xF87171,
  reading: 0x93C5FD, readOk: 0x86EFAC, manual: 0xFDBA74, // BCR 與磅秤（ADR-0027）
};
export const COLOR = {
  frame: 0x64748B, beam: 0xF59E0B, cargo: 0x93C5FD, rail: 0x94A3B8, conveyor: 0x94A3B8, blocked: 0xDC2626,
  slab: 0xE2E8F0, shaft: 0x93C5FD, selected: 0x2563EB, issue: 0xDC2626, presenceOn: 0x22C55E, presenceOff: 0x334155, presenceUnknown: 0xCBD5E1,
};

const unitBox = new THREE.BoxGeometry(1, 1, 1);
/** 半徑 1、長 1、軸沿 z 的圓柱（滾筒、車輪）。 */
const rollerGeometry = new THREE.CylinderGeometry(1, 1, 1, 12).rotateX(Math.PI / 2);
export { unitBox };

export function box(w, h, d, material, x = 0, y = 0, z = 0) {
  const m = new THREE.Mesh(unitBox, material);
  m.scale.set(Math.max(w, 0.01), Math.max(h, 0.01), Math.max(d, 0.01));
  m.position.set(x, y, z);
  return m;
}

/** 貨箱上的標示（#125）：text 為 null 時隱藏。標籤掛在貨箱上，跟著貨物移動。 */
export function setCargoLabel(item, text) {
  if (!item.cargo) return;
  if (!item.cargoLabel) {
    const div = document.createElement('div');
    div.className = 'cargo-label';
    item.cargoLabel = new CSS2DObject(div);
    item.cargoLabel.center.set(0.5, 0.5);
    item.cargo.add(item.cargoLabel);
  }
  item.cargoLabel.element.textContent = text || '';
  item.cargoLabel.visible = !!text;
}

export function setColor(mesh, color, opacity = 1) {
  if (!mesh) return;
  mesh.material.color.setHex(color);
  mesh.material.opacity = opacity;
  mesh.material.transparent = opacity < 1 || mesh.material.transparent;
}

/**
 * 建立 3D 畫面。opts.mouseButtons：OrbitControls 的滑鼠分配；opts.onLabelClick(id)：點元素名稱；
 * opts.labelAria：標籤的無障礙名稱是否固定為元素名稱（UI 自動化以名稱找元素）。
 */
export function createViewer(opts = {}) {
  const view = document.getElementById('view');
  let renderer;
  try {
    renderer = new THREE.WebGLRenderer({ antialias: true });
    if (!renderer.getContext()) throw new Error('沒有 WebGL context');
  } catch (err) {
    post({ kind: 'error', message: `WebGL 無法使用（可能是顯示卡驅動程式的問題）：${err && err.message ? err.message : err}` });
    throw err;
  }
  renderer.setPixelRatio(window.devicePixelRatio);
  renderer.setClearColor(0xF8FAFC);
  view.appendChild(renderer.domElement);

  const labels = new CSS2DRenderer();
  labels.domElement.id = 'labels';
  view.appendChild(labels.domElement);

  const scene = new THREE.Scene();
  scene.add(new THREE.HemisphereLight(0xFFFFFF, 0x94A3B8, 2.2));
  const sun = new THREE.DirectionalLight(0xFFFFFF, 1.6);
  sun.position.set(30, 60, 20);
  scene.add(sun);

  const perspective = new THREE.PerspectiveCamera(45, 1, 0.1, 5000);
  const orthographic = new THREE.OrthographicCamera(-10, 10, 10, -10, -5000, 5000);
  let camera = perspective;
  const controls = new OrbitControls(camera, renderer.domElement);
  controls.mouseButtons = opts.mouseButtons || { LEFT: THREE.MOUSE.ROTATE, MIDDLE: THREE.MOUSE.DOLLY, RIGHT: THREE.MOUSE.PAN };
  controls.enableDamping = false;
  controls.maxPolarAngle = Math.PI / 2 - 0.02;

  let root = new THREE.Group();
  scene.add(root);
  let slabs = new THREE.Group();
  scene.add(slabs);

  /** 元素 id → { data, group, body, … } */
  const items = new Map();
  let floors = new Map(); // 樓層名稱 → { name, elevation, height }
  let floorList = [];
  let defaultView = null;
  let projection = 'perspective';
  const frameHooks = [];

  const mat = (color, o = {}) => new THREE.MeshLambertMaterial({ color, ...o });
  const elevationOf = (floor) => (floors.has(floor) ? floors.get(floor).elevation : 0);
  /** 元素的地板高度：樓層地板，上層的元素再加上層高度（base）。 */
  const baseOf = (e) => elevationOf(e.floor) + (e.base || 0);
  /** 樓層中某個層段（'upper' 或其他＝下層）的地板高度。 */
  const deckElevation = (floor, deck) => elevationOf(floor) + (deck === 'upper' && floors.has(floor) ? floors.get(floor).upper || 0 : 0);

  function place(group, e, elevation) {
    group.position.set(e.x + e.w / 2, elevation, e.y + e.h / 2);
    group.rotation.y = -THREE.MathUtils.degToRad(e.rotation || 0);
  }

  function makeLabel(e, aux) {
    const div = document.createElement('button');
    div.type = 'button';
    div.className = 'label' + (aux ? ' aux' : '');
    div.setAttribute('aria-label', e.name); // 固定為元素名稱（UI 自動化以名稱找元素）
    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = e.name;
    const summary = document.createElement('span');
    summary.className = 'summary';
    div.append(name, summary);
    div.addEventListener('click', (ev) => { ev.stopPropagation(); if (opts.onLabelClick) opts.onLabelClick(e.id, ev); });
    div.addEventListener('pointerdown', (ev) => ev.stopPropagation());
    const obj = new CSS2DObject(div);
    obj.center.set(0.5, 1);
    return { obj, div, name, summary };
  }

  // ---- 各種元素的外觀（簡化的幾何，ADR-0017 第 11 點；設備特徵 2026-11-14 補充） ----
  // 一般自動倉儲設備的樣式，不使用任何廠商的模型或標誌。回放的狀態顏色只塗在主體（item.body），
  // 滾筒、立柱、車輪、保險桿等細節維持固定顏色，俯視時也看得出種類。

  const frameMat = mat(COLOR.frame);
  const rollerMat = mat(0x94A3B8);
  const darkMat = mat(0x1F2937);
  const bumperMat = mat(0xFACC15);
  const markMat = mat(0xF59E0B);

  function instanced(matrices, material, geometry = unitBox) {
    const m = new THREE.InstancedMesh(geometry, material, Math.max(matrices.length, 1));
    matrices.forEach((x, i) => m.setMatrixAt(i, x));
    m.count = matrices.length;
    m.instanceMatrix.needsUpdate = true;
    return m;
  }

  const q0 = new THREE.Quaternion();
  const at = (x, y, z, sx, sy, sz) => new THREE.Matrix4().compose(new THREE.Vector3(x, y, z), q0, new THREE.Vector3(sx, sy, sz));

  /** 滾筒：軸沿 z（深度方向），沿 x 依間距排列；length 為排列的長度、width 為滾筒長度。 */
  function rollers(length, width, y, pitch = 0.18, r = 0.04) {
    const n = Math.max(1, Math.min(400, Math.floor(length / pitch)));
    const step = length / n;
    const list = [];
    for (let i = 0; i < n; i++) list.push(at(-length / 2 + step * (i + 0.5), y, 0, r, r, width));
    return instanced(list, rollerMat, rollerGeometry);
  }

  /** 四支腳：寬 w、深 d 的四角，高 h。 */
  function legs(w, d, h, size = 0.07) {
    const list = [];
    for (const sx of [-1, 1]) for (const sz of [-1, 1]) list.push(at(sx * (w / 2 - size), h / 2, sz * (d / 2 - size), size, h, size));
    return instanced(list, frameMat);
  }

  /** 四支腳撐起一層台面（狀態顏色），上面有滾筒；guards 為 true 時加兩側護欄。 */
  function deckLook(e, item, guards = true) {
    const top = e.height;
    item.group.add(legs(e.w, e.h, top - 0.1));
    item.body = box(e.w - 0.08, 0.05, e.h - 0.08, mat(LOOK.unknown), 0, top - 0.11, 0);
    item.group.add(item.body);
    if (guards) item.group.add(instanced([at(0, top - 0.02, -e.h / 2 + 0.03, e.w, 0.1, 0.06), at(0, top - 0.02, e.h / 2 - 0.03, e.w, 0.1, 0.06)], frameMat));
    item.group.add(rollers(e.w - 0.1, e.h - 0.16, top - 0.05));
    return top;
  }

  // 黃色網狀圍欄（ADR-0020）：立柱、上下橫桿與半透明的網面
  const fenceMat = mat(0xEAB308);
  const meshMat = mat(0xFACC15, { transparent: true, opacity: 0.35, side: THREE.DoubleSide, depthWrite: false });

  /** 一段圍欄：沿 x 長 len，從 y0 到 y1；posts 為 true 時每約 2 公尺一支立柱。 */
  function fencePanel(len, y0, y1, posts = true) {
    const g = new THREE.Group();
    const h = y1 - y0;
    g.add(box(len, h, 0.02, meshMat, 0, y0 + h / 2, 0));
    const bars = [at(0, y1 - 0.03, 0, len, 0.05, 0.05), at(0, y0 + 0.05, 0, len, 0.05, 0.05)];
    if (posts) {
      const n = Math.max(1, Math.round(len / 2));
      for (let i = 0; i <= n; i++) bars.push(at(-len / 2 + (len / n) * i, (y0 + y1) / 2, 0, 0.06, h, 0.06));
    }
    g.add(instanced(bars, fenceMat));
    return g;
  }

  /**
   * 升降平台：底座、兩支立柱與頂部橫樑、中間的平台（狀態顏色）與滾筒。
   * 滾筒的軸沿寬度方向（2026-11-16 使用者要求轉 90 度）。傳回平台頂面的高度。
   */
  function liftLook(e, item) {
    const mast = Math.min(0.14, e.w / 6);
    item.group.add(box(e.w, 0.08, e.h, darkMat, 0, 0.04, 0));
    item.group.add(instanced([at(-e.w / 2 + mast / 2, e.height / 2, 0, mast, e.height, e.h * 0.9), at(e.w / 2 - mast / 2, e.height / 2, 0, mast, e.height, e.h * 0.9)], frameMat));
    item.group.add(box(e.w, 0.1, mast, frameMat, 0, e.height - 0.05, 0));
    item.body = box(e.w - mast * 2 - 0.04, 0.12, e.h * 0.85, mat(LOOK.unknown), 0, e.height * 0.45, 0);
    item.group.add(item.body);
    const platform = e.height * 0.45 + 0.08;
    const r = rollers(e.h * 0.75, e.w - mast * 2 - 0.1, platform, 0.18, 0.035);
    r.rotation.y = Math.PI / 2;
    item.group.add(r);
    return platform;
  }

  function buildStation(e, item) {
    // Conv（ADR-0026；2026-11-16 使用者要求的輸送站外觀）：升降平台的外觀，加上在席指示燈與貨物
    const platform = liftLook(e, item);
    item.light = new THREE.Mesh(new THREE.SphereGeometry(Math.min(0.18, Math.min(e.w, e.h) / 4), 12, 8), mat(COLOR.presenceUnknown, { transparent: true, opacity: 0.6 }));
    item.light.position.set(e.w / 2 - 0.2, e.height + 0.12, -e.h / 2 + 0.2);
    item.group.add(item.light);
    // 貨物放在平台上，高度不超過頂部橫樑（站點預設高 0.8 公尺時約 0.24 公尺）
    const cargoH = Math.max(0.2, Math.min(0.6, e.height - 0.1 - platform - 0.02));
    item.cargo = box(Math.min(e.w, 1.1) * 0.6, cargoH, Math.min(e.h, 1.1) * 0.8, mat(COLOR.cargo), 0, platform + cargoH / 2, 0);
    item.cargo.visible = false;
    item.group.add(item.cargo);
  }

  function buildVehicle(e, item) {
    // 軌道車：低矮的車體（狀態顏色）、四個車輪、兩端黃色保險桿、頂面的輸送滾筒
    const bodyH = e.height * 0.7;
    const clearance = 0.08;
    item.body = box(e.w - 0.16, bodyH - clearance, e.h * 0.85, mat(LOOK.unknown, { transparent: true }), 0, clearance + (bodyH - clearance) / 2, 0);
    item.group.add(item.body);
    const wr = Math.min(0.14, bodyH / 2);
    const wheels = [];
    for (const sx of [-1, 1]) for (const sz of [-1, 1]) wheels.push(at(sx * (e.w / 2 - 0.3), wr, sz * (e.h * 0.425 + 0.03), wr, wr, 0.08));
    item.group.add(instanced(wheels, darkMat, rollerGeometry));
    item.group.add(instanced([at(-e.w / 2 + 0.04, clearance + bodyH * 0.35, 0, 0.08, bodyH * 0.5, e.h * 0.85), at(e.w / 2 - 0.04, clearance + bodyH * 0.35, 0, 0.08, bodyH * 0.5, e.h * 0.85)], bumperMat));
    item.top = box(e.w * 0.8, e.height - bodyH, e.h * 0.7, mat(0x475569, { transparent: true }), 0, bodyH + (e.height - bodyH) / 2, 0);
    item.group.add(item.top);
    // 頂面滾筒：軸沿長邊（2026-11-16 使用者要求轉 90 度，ADR-0020）
    const topRollers = rollers(e.h * 0.62, e.w * 0.78, e.height + 0.02, 0.18, 0.035);
    topRollers.rotation.y = Math.PI / 2;
    item.group.add(topRollers);
    item.cargo = box(Math.min(e.w, 1.1) * 0.8, 0.8, Math.min(e.h, 1.1) * 0.8, mat(COLOR.cargo, { transparent: true }), 0, e.height + 0.45, 0);
    item.cargo.visible = false;
    item.group.add(item.cargo);
  }

  function buildRm(e, item) {
    // RM（堆高起重機，ADR-0019 第 6 點）：底部走行台車（狀態顏色）、兩支立柱、頂部連桿、沿立柱上下的載貨台
    const mast = Math.min(0.18, e.w / 8);
    const baseH = 0.35;
    item.body = box(e.w, baseH, e.h, mat(LOOK.unknown, { transparent: true }), 0, baseH / 2, 0);
    item.group.add(item.body);
    item.group.add(instanced([
      at(-e.w / 2 + mast / 2, e.height / 2, 0, mast, e.height, mast * 1.6),
      at(e.w / 2 - mast / 2, e.height / 2, 0, mast, e.height, mast * 1.6),
    ], frameMat));
    item.group.add(box(e.w, 0.15, mast * 1.6, frameMat, 0, e.height - 0.075, 0));
    item.group.add(instanced([at(-e.w / 2 + 0.05, baseH * 0.5, 0, 0.08, baseH * 0.6, e.h * 0.9), at(e.w / 2 - 0.05, baseH * 0.5, 0, 0.08, baseH * 0.6, e.h * 0.9)], bumperMat));
    // 載貨台：在兩支立柱之間，向料架兩側伸出（深 e.h）；高度由狀態的 lift 決定
    item.carriage = new THREE.Group();
    item.carriage.add(box(e.w - mast * 2 - 0.04, 0.12, e.h * 1.1, mat(0x475569, { transparent: true }), 0, 0.06, 0));
    // 載貨台的滾筒：軸沿寬度方向（2026-11-16 使用者要求轉 90 度，ADR-0020 補充）
    const carriageRollers = rollers(e.h, e.w - mast * 2 - 0.1, 0.15, 0.18, 0.035);
    carriageRollers.rotation.y = Math.PI / 2;
    item.carriage.add(carriageRollers);
    item.cargo = box(Math.min(e.w, 1.1) * 0.7, 0.8, Math.min(e.h, 1.1) * 0.8, mat(COLOR.cargo, { transparent: true }), 0, 0.6, 0);
    item.cargo.visible = false;
    item.carriage.add(item.cargo);
    item.carriage.position.y = baseH + 0.05;
    item.baseH = baseH;
    item.group.add(item.carriage);
  }

  const towerColors = [0xDC2626, 0x2563EB, 0xF8FAFC, 0x16A34A, 0xFACC15]; // 紅、藍、白、綠、黃（由上而下）

  function buildWorkstation(e, item) {
    // 工站點（ADR-0020）：台面與滾筒、在席指示燈與貨物，一角有 5 色燈柱（裝飾，不代表狀態）
    const top = deckLook(e, item);
    item.light = new THREE.Mesh(new THREE.SphereGeometry(Math.min(0.18, Math.min(e.w, e.h) / 4), 12, 8), mat(COLOR.presenceUnknown, { transparent: true, opacity: 0.6 }));
    item.light.position.set(e.w / 2 - 0.2, top + 0.12, -e.h / 2 + 0.2);
    item.group.add(item.light);
    item.cargo = box(Math.min(e.w, 1.1) * 0.8, 0.8, Math.min(e.h, 1.1) * 0.8, mat(COLOR.cargo), 0, top + 0.4, 0);
    item.cargo.visible = false;
    item.group.add(item.cargo);
    const pole = Math.max(1.2, e.height + 1.0);
    const px = -e.w / 2 + 0.12;
    const pz = -e.h / 2 + 0.12;
    item.group.add(box(0.05, pole, 0.05, frameMat, px, pole / 2, pz));
    const seg = 0.14;
    towerColors.forEach((c, i) => item.group.add(box(0.12, seg - 0.01, 0.12, mat(c), px, pole + seg * (towerColors.length - i - 0.5), pz)));
  }

  function buildFenceGate(e, item) {
    // 圍欄門（ADR-0020）：門高約 1.8 公尺（畫成關著），上方到元素高度為黃色網狀，門邊有手動／自動旋鈕（裝飾）
    const door = Math.min(1.8, e.height);
    item.body = box(e.w - 0.08, door - 0.05, 0.03, mat(0xFDE68A, { transparent: true, opacity: 0.6, side: THREE.DoubleSide }), 0, (door - 0.05) / 2 + 0.05, 0);
    item.group.add(item.body);
    item.group.add(instanced([at(-e.w / 2 + 0.03, e.height / 2, 0, 0.06, e.height, 0.06), at(e.w / 2 - 0.03, e.height / 2, 0, 0.06, e.height, 0.06),
      at(0, door, 0, e.w, 0.06, 0.06)], fenceMat));
    if (e.height > door + 0.05) item.group.add(fencePanel(e.w, door, e.height, false));
    item.group.add(box(0.12, 0.18, 0.06, darkMat, e.w / 2 + 0.1, 1.2, 0.05), box(0.05, 0.05, 0.03, mat(0xEF4444), e.w / 2 + 0.1, 1.2, 0.095));
  }

  // EQ 門的方向（以元件自己的座標）：把門的外側（+z）轉到那一側
  const doorTurn = { zMax: 0, zMin: Math.PI, xMax: Math.PI / 2, xMin: -Math.PI / 2 };

  function buildEq(e, item) {
    // EQ（ADR-0020 補充）：其他公司的對接設備；像洗衣機或單門冰箱的箱體，一扇門朝緊鄰的 Conv（開為推估）
    item.body = box(e.w * 0.98, e.height, e.h * 0.98, mat(0xF1F5F9), 0, e.height / 2, 0);
    item.group.add(item.body);
    item.group.add(box(e.w, 0.06, e.h, darkMat, 0, 0.03, 0)); // 底座
    const side = e.door || 'zMax';
    const along = side === 'xMin' || side === 'xMax' ? e.h : e.w; // 門的寬度
    const depth = side === 'xMin' || side === 'xMax' ? e.w : e.h;
    const holder = new THREE.Group();
    holder.rotation.y = doorTurn[side] ?? 0;
    holder.position.set(0, 0, 0);
    const doorW = along * 0.86;
    const doorH = e.height * 0.9;
    item.door = new THREE.Group(); // 鉸鏈在門的左側
    item.door.position.set(-doorW / 2, 0, depth / 2 + 0.01);
    const panel = box(doorW, doorH, 0.04, mat(0xCBD5E1), doorW / 2, 0.06 + doorH / 2, 0.02);
    const glass = new THREE.Mesh(new THREE.CylinderGeometry(Math.min(doorW, doorH) * 0.28, Math.min(doorW, doorH) * 0.28, 0.02, 24), mat(0x334155, { transparent: true, opacity: 0.7 }));
    glass.rotation.x = Math.PI / 2;
    glass.position.set(doorW / 2, 0.06 + doorH * 0.55, 0.05);
    const handle = box(0.04, doorH * 0.3, 0.04, darkMat, doorW - 0.08, 0.06 + doorH / 2, 0.06);
    item.door.add(panel, glass, handle);
    holder.add(item.door);
    item.group.add(holder);
  }

  function buildBcr(e, item) {
    // BCR（ADR-0027）：立柱上的讀取頭（狀態顏色）與鏡頭；讀取中時從鏡頭射出藍色掃描光束，對準所屬 Conv 的台面
    const head = Math.min(0.3, Math.max(0.12, Math.min(e.w, e.h)));
    item.group.add(box(0.05, e.height, 0.05, frameMat, 0, e.height / 2, 0));
    item.group.add(box(Math.max(0.2, e.w * 0.6), 0.04, Math.max(0.2, e.h * 0.6), darkMat, 0, 0.02, 0));
    item.body = box(head, head * 0.7, head, mat(LOOK.unknown), 0, e.height + head * 0.35, 0);
    item.group.add(item.body);
    const lens = new THREE.Vector3(0, e.height + head * 0.35, 0);
    // 光束的終點：所屬 Conv 的台面中心（世界座標轉成元件自己的座標）；沒有所屬 Conv 時朝前方 1.5 公尺
    item.group.updateMatrixWorld(true);
    const target = e.aim ? item.group.worldToLocal(new THREE.Vector3(e.aim[0], baseOf(e) + e.aim[2], e.aim[1])) : new THREE.Vector3(0, 0.3, 1.5);
    const dir = target.clone().sub(lens);
    const len = Math.max(dir.length(), 0.1);
    const beam = new THREE.Mesh(new THREE.ConeGeometry(Math.min(0.35, len * 0.25), len, 16, 1, true),
      new THREE.MeshBasicMaterial({ color: 0x3B82F6, transparent: true, opacity: 0.35, depthWrite: false, side: THREE.DoubleSide }));
    beam.position.copy(lens.clone().add(dir.clone().multiplyScalar(0.5)));
    beam.quaternion.setFromUnitVectors(new THREE.Vector3(0, -1, 0), dir.clone().normalize()); // 錐尖在鏡頭、底面在台面
    beam.visible = false;
    item.beam = beam;
    item.group.add(beam);
  }

  function buildScale(e, item) {
    // 磅秤（ADR-0027）：貼在地板上的秤台（狀態顏色）與深色外框，一角有顯示器
    const t = Math.max(0.05, e.height);
    item.group.add(box(e.w, t * 0.5, e.h, darkMat, 0, t * 0.25, 0));
    item.body = box(e.w * 0.9, t * 0.5, e.h * 0.9, mat(LOOK.unknown), 0, t * 0.75, 0);
    item.group.add(item.body);
    item.group.add(box(0.04, 0.9, 0.04, frameMat, -e.w / 2 + 0.05, 0.45, -e.h / 2 + 0.05));
    item.group.add(box(0.28, 0.18, 0.06, darkMat, -e.w / 2 + 0.05, 0.95, -e.h / 2 + 0.05));
    // 等待中（推估）時秤台上方的提示光圈
    item.beam = new THREE.Mesh(new THREE.RingGeometry(Math.min(e.w, e.h) * 0.3, Math.min(e.w, e.h) * 0.45, 32).rotateX(-Math.PI / 2),
      new THREE.MeshBasicMaterial({ color: 0x3B82F6, transparent: true, opacity: 0.5, depthWrite: false, side: THREE.DoubleSide }));
    item.beam.position.y = t + 0.03;
    item.beam.visible = false;
    item.group.add(item.beam);
  }

  // ---- 現場擺設（ADR-0032）：只是外觀，LOG 沒有紀錄，不推導狀態；小燈只是裝飾，不代表狀態 ----
  // 不設 item.body：回放與編輯器不替它們塗狀態顏色，保持原本的黑、白、紅。

  const ledColors = [0x22C55E, 0x3B82F6, 0xF59E0B]; // 綠、藍、琥珀；避開回放中代表異常的紅色
  const ledOff = new THREE.Color(0x1E293B);
  /** 會閃的小燈（InstancedMesh）；每約 0.2 秒隨機切換一部分。 */
  const blinkers = new Set();

  /** 小燈：list 為各燈的位置 [x, y, z]；隨機給綠、藍、琥珀其中一色，登記閃爍。 */
  function leds(item, list) {
    const m = instanced(list.map(([x, y, z]) => at(x, y, z, 0.022, 0.022, 0.012)), new THREE.MeshBasicMaterial({ color: 0xFFFFFF }));
    const on = list.map(() => new THREE.Color(ledColors[Math.floor(Math.random() * ledColors.length)]));
    const lit = list.map(() => Math.random() < 0.6);
    lit.forEach((v, i) => m.setColorAt(i, v ? on[i] : ledOff));
    m.userData.blink = { on, lit };
    (item.leds ||= []).push(m);
    blinkers.add(m);
    return m;
  }

  /** 機櫃內一格格的設備（深灰）與每格前後的小燈；ledSides 為要畫小燈的面（1 正面、-1 背面）。 */
  function cabinetUnits(e, item, t, ledSides) {
    const top = e.height - 0.12;
    const n = Math.max(3, Math.min(24, Math.floor((top - 0.15) / 0.16)));
    const pitch = (top - 0.15) / n;
    const depth = Math.max(0.1, e.h - 0.24);
    const units = [];
    const dots = [];
    const inner = e.w - 2 * t - 0.06;
    for (let i = 0; i < n; i++) {
      const y = 0.15 + pitch * (i + 0.5);
      units.push(at(0, y, 0, inner, pitch * 0.72, depth));
      for (const s of ledSides) {
        const k = 3 + ((i * 5) % 4); // 每格 3～6 個燈，看起來不整齊
        for (let j = 0; j < k; j++) dots.push([-inner / 2 + 0.05 + j * 0.04, y, s * (depth / 2 + 0.007)]);
      }
    }
    item.group.add(instanced(units, mat(0x374151)));
    if (dots.length) item.group.add(leds(item, dots));
  }

  /** 網狀門：半透明的網面、門框與細格線；z 為門所在的深度。 */
  function meshDoor(w, h, z, color) {
    const g = new THREE.Group();
    g.add(box(w - 0.04, h - 0.12, 0.008, mat(color, { transparent: true, opacity: 0.3, side: THREE.DoubleSide, depthWrite: false }), 0, h / 2, z));
    const frame = [at(0, h - 0.05, z, w, 0.04, 0.02), at(0, 0.11, z, w, 0.04, 0.02), at(-w / 2 + 0.02, h / 2 + 0.03, z, 0.04, h - 0.16, 0.02), at(w / 2 - 0.02, h / 2 + 0.03, z, 0.04, h - 0.16, 0.02)];
    const grid = [];
    const nx = Math.max(2, Math.round(w / 0.06));
    for (let i = 1; i < nx; i++) grid.push(at(-w / 2 + (w / nx) * i, h / 2 + 0.03, z, 0.006, h - 0.16, 0.012));
    const ny = Math.max(2, Math.round((h - 0.16) / 0.06));
    for (let i = 1; i < ny; i++) grid.push(at(0, 0.13 + ((h - 0.16) / ny) * i, z, w - 0.04, 0.006, 0.012));
    g.add(instanced(frame, mat(color)));
    g.add(instanced(grid, mat(color, { transparent: true, opacity: 0.55 })));
    g.add(box(0.03, 0.2, 0.03, mat(0x94A3B8), w / 2 - 0.08, h * 0.55, z + Math.sign(z || 1) * 0.02)); // 把手
    return g;
  }

  /** 機櫃外殼：頂板、底座、左右側板。 */
  function cabinetShell(e, color, t) {
    const shell = mat(color);
    return instanced([at(0, e.height - t / 2, 0, e.w, t, e.h), at(0, 0.05, 0, e.w, 0.1, e.h),
      at(-e.w / 2 + t / 2, e.height / 2, 0, t, e.height, e.h), at(e.w / 2 - t / 2, e.height / 2, 0, t, e.height, e.h)], shell);
  }

  function buildServerCabinet(e, item, white) {
    // Server 機櫃（黑）與 AP Server 機櫃（白）：正反面網狀門，透過網門看得到設備與閃爍的小燈（ADR-0032）
    const t = 0.03;
    item.group.add(cabinetShell(e, white ? 0xF8FAFC : 0x111827, t));
    cabinetUnits(e, item, t, white ? [1] : [1, -1]); // Server 機櫃前後都有燈；AP Server 機櫃只有正面
    const door = white ? 0xCBD5E1 : 0x0F172A;
    item.group.add(meshDoor(e.w, e.height, e.h / 2 - 0.01, door), meshDoor(e.w, e.height, -e.h / 2 + 0.01, door));
  }

  function buildStationPc(e, item) {
    // 工站電腦（ADR-0032）：白色機櫃；正面下半部白色門板、上半部透明，裡面放 PC 主機與螢幕
    const t = 0.03;
    const white = mat(0xF8FAFC);
    const mid = e.height * 0.5;
    item.group.add(cabinetShell(e, 0xF8FAFC, t));
    item.group.add(box(e.w - 2 * t, e.height - 0.1, t, white, 0, e.height / 2 + 0.05, -e.h / 2 + t / 2)); // 背板
    item.group.add(box(e.w - 2 * t, mid - 0.1, t, white, 0, (mid + 0.1) / 2, e.h / 2 - t / 2)); // 下半部門板
    item.group.add(box(0.03, 0.15, 0.03, mat(0x94A3B8), e.w / 2 - 0.08, mid * 0.6, e.h / 2 + 0.01)); // 把手
    item.group.add(box(e.w - 2 * t, 0.02, e.h - 2 * t, mat(0xE5E7EB), 0, mid, 0)); // 隔板
    item.group.add(box(e.w - 2 * t, e.height - mid - t, 0.008,
      mat(0xBFDBFE, { transparent: true, opacity: 0.25, side: THREE.DoubleSide, depthWrite: false }), 0, mid + (e.height - mid - t) / 2, e.h / 2 - 0.005)); // 上半部透明門
    const room = e.height - mid - t - 0.02; // 上半部的高度
    const towerH = Math.min(0.42, room * 0.8);
    const towerD = Math.min(0.42, e.h * 0.7);
    const tx = -e.w / 2 + t + 0.02 + 0.09;
    item.group.add(box(0.18, towerH, towerD, darkMat, tx, mid + 0.01 + towerH / 2, 0)); // PC 主機
    item.group.add(box(0.02, 0.02, 0.01, new THREE.MeshBasicMaterial({ color: 0x22C55E }), tx, mid + 0.01 + towerH * 0.85, towerD / 2 + 0.006)); // 電源燈
    const screenW = Math.max(0.15, Math.min(0.36, e.w - 2 * t - 0.26));
    const screenH = Math.min(screenW * 0.62, room * 0.6);
    const sx = tx + 0.09 + 0.02 + screenW / 2;
    item.group.add(box(0.1, 0.015, 0.1, darkMat, sx, mid + 0.02, 0)); // 螢幕底座
    item.group.add(box(0.03, 0.08, 0.03, darkMat, sx, mid + 0.065, 0));
    item.group.add(box(screenW, screenH, 0.025, darkMat, sx, mid + 0.1 + screenH / 2, 0.02));
    item.group.add(box(screenW - 0.02, screenH - 0.02, 0.004, new THREE.MeshBasicMaterial({ color: 0x1E40AF }), sx, mid + 0.1 + screenH / 2, 0.034)); // 畫面
  }

  function buildKiosk(e, item) {
    // 自助機（ADR-0032）：紅色立式機台；斜放的觸控螢幕、讀卡區與出單口；不放商標、圖案或文字
    const red = mat(0xDC2626);
    const baseH = Math.min(0.85, e.height * 0.55);
    const upperD = e.h * 0.6;
    const upperZ = -e.h / 2 + upperD / 2;
    item.group.add(box(e.w, baseH, e.h, red, 0, baseH / 2, 0)); // 下半部
    item.group.add(box(e.w, e.height - baseH, upperD, red, 0, baseH + (e.height - baseH) / 2, upperZ)); // 上半部
    item.group.add(box(e.w * 1.02, 0.06, e.h * 1.02, darkMat, 0, 0.03, 0)); // 底座
    item.group.add(box(e.w * 1.01, 0.05, upperD * 1.02, mat(0xF8FAFC), 0, e.height - 0.12, upperZ)); // 上方的白色飾條
    const front = upperZ + upperD / 2;
    const screenH = Math.min(0.45, (e.height - baseH) * 0.55);
    const screen = new THREE.Group(); // 觸控螢幕：稍微往後仰
    screen.position.set(0, baseH + 0.08 + screenH / 2, front + 0.02);
    screen.rotation.x = -0.18;
    screen.add(box(e.w * 0.82, screenH, 0.04, darkMat), box(e.w * 0.74, screenH * 0.86, 0.006, new THREE.MeshBasicMaterial({ color: 0x1E40AF }), 0, 0, 0.022));
    item.group.add(screen);
    const ledge = new THREE.Group(); // 下半部頂面前方的斜台與讀卡區
    ledge.position.set(0, baseH + 0.02, front + (e.h / 2 - front) / 2);
    ledge.rotation.x = 0.25;
    ledge.add(box(e.w * 0.9, 0.03, e.h / 2 - front, mat(0xB91C1C)), box(0.12, 0.012, 0.08, darkMat, e.w * 0.22, 0.02, 0));
    item.group.add(ledge);
    item.group.add(box(e.w * 0.4, 0.025, 0.01, darkMat, 0, baseH * 0.62, e.h / 2 + 0.005)); // 出單口
  }

  function buildFence(e, item) {
    // 圍欄（ADR-0020）：沿折線的黃色網狀圍欄，不參與狀態
    const elevation = baseOf(e);
    const pts = e.path || [];
    for (let i = 0; i + 1 < pts.length; i++) {
      const [x1, y1] = pts[i];
      const [x2, y2] = pts[i + 1];
      const len = Math.hypot(x2 - x1, y2 - y1);
      if (len < 1e-6) continue;
      const seg = fencePanel(len, 0, e.height);
      seg.position.set((x1 + x2) / 2, elevation, (y1 + y2) / 2);
      seg.rotation.y = -Math.atan2(y2 - y1, x2 - x1);
      item.group.add(seg);
    }
  }

  function buildFireDoor(e, item) {
    // 防火門：兩端的門框立柱與門板（狀態顏色：開綠、關紅）
    const along = e.w >= e.h;
    const len = along ? e.w : e.h;
    const t = Math.max(along ? e.h : e.w, 0.1);
    const post = Math.min(0.18, len / 6);
    const posts = along
      ? [at(-len / 2 + post / 2, e.height / 2, 0, post, e.height, t + 0.1), at(len / 2 - post / 2, e.height / 2, 0, post, e.height, t + 0.1)]
      : [at(0, e.height / 2, -len / 2 + post / 2, t + 0.1, e.height, post), at(0, e.height / 2, len / 2 - post / 2, t + 0.1, e.height, post)];
    item.group.add(instanced(posts, frameMat));
    item.body = along
      ? box(len - post * 2, e.height * 0.95, t, mat(LOOK.unknown, { transparent: true }), 0, e.height * 0.475, 0)
      : box(t, e.height * 0.95, len - post * 2, mat(LOOK.unknown, { transparent: true }), 0, e.height * 0.475, 0);
    item.group.add(item.body);
  }

  function buildArea(e, item) {
    // 區域：地板上的淡色塊加黃色邊線
    item.body = box(e.w, 0.02, e.h, mat(LOOK.auxiliary, { transparent: true, opacity: 0.15, depthWrite: false }), 0, 0.03, 0);
    item.group.add(item.body);
    const t = 0.08;
    item.group.add(instanced([
      at(0, 0.045, -e.h / 2 + t / 2, e.w, 0.01, t), at(0, 0.045, e.h / 2 - t / 2, e.w, 0.01, t),
      at(-e.w / 2 + t / 2, 0.045, 0, t, 0.01, e.h), at(e.w / 2 - t / 2, 0.045, 0, t, 0.01, e.h),
    ], markMat));
  }

  function buildRack(e, item) {
    const levels = e.levels || 1;
    const lh = e.levelHeight || 1.2;
    const cols = e.colFrom != null && e.colTo != null && e.colTo >= e.colFrom ? e.colTo - e.colFrom + 1 : 1;
    item.cols = cols;
    const postSize = 0.08;
    const posts = [];
    const ties = [];
    for (let c = 0; c <= cols; c++) {
      const x = -e.w / 2 + (e.w / cols) * c;
      for (const z of [-e.h / 2, e.h / 2]) posts.push(at(x, e.height / 2, z, postSize, e.height, postSize));
      // 前後立柱之間的連桿（頂部與底部）：俯視時看得出每一列
      ties.push(at(x, e.height - 0.03, 0, 0.05, 0.05, e.h), at(x, 0.1, 0, 0.05, 0.05, e.h));
    }
    const beams = [];
    for (let l = 0; l <= levels; l++) {
      const y = Math.min(l * lh, e.height - 0.04) + 0.04;
      for (const z of [-e.h / 2, e.h / 2]) beams.push(at(0, y, z, e.w, 0.08, 0.06));
    }
    item.group.add(instanced(posts, frameMat), instanced(ties, frameMat), instanced(beams, mat(COLOR.beam)));
    // 點選用的透明外框（料架的列由點到的位置換算）
    item.body = box(e.w, e.height, e.h, new THREE.MeshBasicMaterial({ visible: false }), 0, e.height / 2, 0);
    item.group.add(item.body);
    item.slots = new THREE.InstancedMesh(unitBox, mat(COLOR.cargo), cols * levels);
    item.slots.count = 0;
    item.group.add(item.slots);
    item.slotSize = { w: e.w / cols, h: e.h, lh };
  }

  function buildElevator(e, item) {
    const served = (e.servedFloors || []).filter((f) => floors.has(f));
    const elevations = served.map((f) => floors.get(f).elevation);
    const bottom = elevations.length ? Math.min(...elevations) : 0;
    const top = elevations.length ? Math.max(...elevations) + e.height + 0.3 : e.height;
    const H = top - bottom;
    // 垂直井道跨越服務的樓層：四角立柱、頂部橫樑、透明壁面
    const shaft = box(e.w, H, e.h, mat(COLOR.shaft, { transparent: true, opacity: 0.1, depthWrite: false }), 0, H / 2, 0);
    item.group.add(shaft);
    const p = 0.1;
    const corners = [];
    for (const sx of [-1, 1]) for (const sz of [-1, 1]) corners.push(at(sx * (e.w / 2 - p / 2), H / 2, sz * (e.h / 2 - p / 2), p, H, p));
    item.group.add(instanced(corners, frameMat));
    item.group.add(instanced([at(0, H - 0.05, -e.h / 2 + p / 2, e.w, 0.1, p), at(0, H - 0.05, e.h / 2 - p / 2, e.w, 0.1, p)], frameMat));
    item.group.position.y = bottom;
    item.bottom = bottom;
    // 台車：車廂（狀態顏色）加頂面滾筒
    item.car = new THREE.Group();
    item.body = box(e.w * 0.8, e.height * 0.85, e.h * 0.8, mat(LOOK.unknown, { transparent: true }), 0, e.height * 0.425, 0);
    item.cargo = box(Math.min(e.w, 1.1) * 0.6, 0.8, Math.min(e.h, 1.1) * 0.6, mat(COLOR.cargo, { transparent: true }), 0, e.height + 0.4, 0);
    item.cargo.visible = false;
    item.car.add(item.body, item.cargo, rollers(e.w * 0.75, e.h * 0.7, e.height * 0.85 + 0.04, 0.18, 0.035));
    // 台車四邊（ADR-0020）：對接的側面畫閘門（開為推估），其餘側面畫圍欄
    const floorY = e.height * 0.85 + 0.08;
    const guardH = 1.1;
    const gates = new Set(e.gates || []);
    item.gates = {};
    const sides = {
      xMin: [-e.w * 0.4, 0, Math.PI / 2, e.h * 0.8], xMax: [e.w * 0.4, 0, Math.PI / 2, e.h * 0.8],
      zMin: [0, -e.h * 0.4, 0, e.w * 0.8], zMax: [0, e.h * 0.4, 0, e.w * 0.8],
    };
    for (const [side, [x, z, ry, len]] of Object.entries(sides)) {
      const part = gates.has(side)
        ? box(len, guardH, 0.04, mat(0xF59E0B, { transparent: true, opacity: 0.85 }), 0, floorY + guardH / 2, 0)
        : fencePanel(len, floorY, floorY + guardH);
      const holder = new THREE.Group();
      holder.add(part);
      holder.position.set(x, 0, z);
      holder.rotation.y = ry;
      if (gates.has(side)) item.gates[side] = part;
      item.car.add(holder);
    }
    item.group.add(item.car);
  }

  function buildConveyor(e, item) {
    // 輸送線：台面（阻斷時變紅）、兩側護欄、滾筒、每 2 公尺一對腳與方向箭頭
    // 兩端在不同層段（toBase）：畫成斜線，整條輸送線沿長度方向傾斜
    const [[x1, y1], [x2, y2]] = e.path;
    const run = Math.max(Math.hypot(x2 - x1, y2 - y1), 0.01);
    const rise = e.toBase != null ? e.toBase - (e.base || 0) : 0;
    const len = Math.hypot(run, rise);
    const width = 0.8;
    item.group.position.set((x1 + x2) / 2, baseOf(e) + rise / 2, (y1 + y2) / 2);
    item.group.rotation.y = -Math.atan2(y2 - y1, x2 - x1);
    item.group.rotation.z = Math.atan2(rise, run);
    item.body = box(len, 0.05, width - 0.1, mat(COLOR.conveyor, { transparent: true, opacity: 0.85 }), 0, e.height - 0.1, 0);
    item.group.add(item.body);
    item.group.add(instanced([at(0, e.height - 0.02, -width / 2 + 0.03, len, 0.1, 0.06), at(0, e.height - 0.02, width / 2 - 0.03, len, 0.1, 0.06)], frameMat));
    item.group.add(rollers(len, width - 0.16, e.height - 0.05));
    const n = Math.max(1, Math.round(len / 2));
    const legList = [];
    for (let i = 0; i <= n; i++) for (const sz of [-1, 1]) legList.push(at(-len / 2 + (len / n) * i, (e.height - 0.1) / 2, sz * (width / 2 - 0.05), 0.06, e.height - 0.1, 0.06));
    item.group.add(instanced(legList, frameMat));
    // 方向箭頭：單向在終點，雙向兩端都有
    const arrow = (dir) => {
      const cone = new THREE.Mesh(new THREE.ConeGeometry(0.3, 0.6, 12), mat(0x475569));
      cone.rotation.z = -dir * Math.PI / 2;
      cone.position.set(dir * (len / 2 - 0.3), e.height + 0.15, 0);
      return cone;
    };
    item.group.add(arrow(1));
    if (e.bidirectional) item.group.add(arrow(-1));
  }

  function buildRail(e, item) {
    // 導軌：兩條平行的鋼軌（間距 0.7 公尺）
    const elevation = baseOf(e);
    const pts = e.path || [];
    const material = mat(0x64748B);
    for (let i = 0; i + 1 < pts.length; i++) {
      const [x1, y1] = pts[i];
      const [x2, y2] = pts[i + 1];
      const len = Math.hypot(x2 - x1, y2 - y1);
      if (len < 1e-6) continue;
      const seg = new THREE.Group();
      seg.position.set((x1 + x2) / 2, elevation, (y1 + y2) / 2);
      seg.rotation.y = -Math.atan2(y2 - y1, x2 - x1);
      seg.add(box(len + 0.05, 0.06, 0.07, material, 0, 0.03, -0.35), box(len + 0.05, 0.06, 0.07, material, 0, 0.03, 0.35));
      item.group.add(seg);
    }
  }

  function disposeItem(item) {
    for (const m of item.leds || []) blinkers.delete(m);
    item.group.traverse((o) => { if (o.isCSS2DObject) o.element.remove(); });
    item.group.removeFromParent();
  }

  function buildElement(e) {
    const old = items.get(e.id);
    if (old) disposeItem(old);
    const item = { data: e, group: new THREE.Group() };
    item.group.userData.id = e.id;
    const elevation = baseOf(e);
    switch (e.type) {
      case 'conv': place(item.group, e, elevation); buildStation(e, item); break; // Conv（原本的站點與原本的 Conv 合併，ADR-0026）
      case 'vehicle': place(item.group, e, elevation); buildVehicle(e, item); break;
      case 'rack': place(item.group, e, elevation); buildRack(e, item); break;
      case 'elevator': place(item.group, e, 0); buildElevator(e, item); break;
      case 'conveyor': buildConveyor(e, item); break;
      case 'rail': buildRail(e, item); break;
      case 'workstation': place(item.group, e, elevation); buildWorkstation(e, item); break;
      case 'fenceGate': place(item.group, e, elevation); buildFenceGate(e, item); break;
      case 'eq': place(item.group, e, elevation); buildEq(e, item); break;
      case 'fence': buildFence(e, item); break;
      case 'rm': place(item.group, e, elevation); buildRm(e, item); break;
      case 'fireDoor': place(item.group, e, elevation); buildFireDoor(e, item); break;
      case 'bcr': place(item.group, e, elevation); buildBcr(e, item); break;
      case 'scale': place(item.group, e, elevation); buildScale(e, item); break;
      case 'serverCabinet': place(item.group, e, elevation); buildServerCabinet(e, item, false); break; // 現場擺設（ADR-0032）
      case 'apServerCabinet': place(item.group, e, elevation); buildServerCabinet(e, item, true); break;
      case 'stationPc': place(item.group, e, elevation); buildStationPc(e, item); break;
      case 'kiosk': place(item.group, e, elevation); buildKiosk(e, item); break;
      case 'area': place(item.group, e, elevation); buildArea(e, item); break;
      case 'label':
        place(item.group, e, elevation);
        // 文字：點選用的透明範圍
        item.body = box(e.w || 1, 0.02, e.h || 1, new THREE.MeshBasicMaterial({ visible: false }), 0, 0.02, 0);
        item.group.add(item.body);
        break;
      default:
        place(item.group, e, elevation);
        item.body = box(e.w || 1, e.height, e.h || 1, mat(LOOK.unknown), 0, e.height / 2, 0);
        item.group.add(item.body);
    }
    if (e.type !== 'rail' && e.type !== 'conveyor' && e.type !== 'fence') {
      const aux = e.type === 'area' || e.type === 'label';
      item.label = makeLabel(e, aux);
      const parent = e.type === 'elevator' ? item.car : item.group;
      item.label.obj.position.set(0, e.type === 'elevator' ? e.height + 0.2 : (e.type === 'area' ? 0.1 : e.height + 0.25), 0);
      parent.add(item.label.obj);
    }
    root.add(item.group);
    items.set(e.id, item);
    return item;
  }

  function contentBounds() {
    const b = new THREE.Box3();
    for (const item of items.values()) b.expandByObject(item.group);
    if (b.isEmpty()) b.set(new THREE.Vector3(0, 0, 0), new THREE.Vector3(60, 0, 40));
    return b;
  }

  /** 每層的樓板：所有元素範圍再加邊界，半透明；最低層不透明。 */
  function buildFloors() {
    slabs.traverse((o) => { if (o.isCSS2DObject) o.element.remove(); });
    slabs.removeFromParent();
    slabs = new THREE.Group();
    scene.add(slabs);
    const bounds = contentBounds();
    const margin = 4;
    const minX = Math.min(bounds.min.x, 0) - margin, minZ = Math.min(bounds.min.z, 0) - margin;
    const w = bounds.max.x - minX + margin, d = bounds.max.z - minZ + margin;
    floorList.forEach((f, i) => {
      const slab = box(w, 0.1, d, mat(COLOR.slab, { transparent: i > 0, opacity: i > 0 ? 0.25 : 1, depthWrite: i === 0 }), minX + w / 2, f.elevation - 0.05, minZ + d / 2);
      slab.userData.floor = f.name;
      slabs.add(slab);
      if (floorList.length > 1) {
        const div = document.createElement('div');
        div.className = 'floor-label';
        div.textContent = f.name;
        const obj = new CSS2DObject(div);
        obj.position.set(minX + 0.5, f.elevation + 0.1, minZ + 0.5);
        obj.center.set(0, 1);
        obj.userData.floor = f.name;
        slabs.add(obj);
      }
    });
    bounds.max.y = Math.max(bounds.max.y, ...floorList.map((f) => f.elevation + f.height));
    return bounds;
  }

  function clearScene() {
    for (const item of items.values()) disposeItem(item);
    items.clear();
    root.removeFromParent();
    root = new THREE.Group();
    scene.add(root);
  }

  /** 整個場景重畫；keepView 時保留目前的視角。 */
  function loadScene(layout, keepView = false) {
    clearScene();
    floorList = layout.floors;
    floors = new Map(layout.floors.map((f) => [f.name, f]));
    for (const e of layout.elements) buildElement(e);
    defaultView = buildFloors();
    if (!keepView) resetView();
    post({ kind: 'loaded', elements: layout.elements.length, floors: layout.floors.length });
  }

  /** 只重畫改變的元素（編輯器拖曳時）。 */
  function patch(elements, removed) {
    for (const id of removed || []) {
      const item = items.get(id);
      if (item) disposeItem(item);
      items.delete(id);
    }
    for (const e of elements || []) buildElement(e);
    defaultView = buildFloors();
    post({ kind: 'loaded', elements: items.size, floors: floorList.length });
  }

  function aspect() {
    return (view.clientWidth || 1) / (view.clientHeight || 1);
  }

  /**
   * 預設視角：回放為斜上方 45 度（ADR-0017）；編輯器的正交投影為正上方俯視（ADR-0018 第 5 點）。自動縮放到看得到所有樓層。
   */
  function resetView() {
    if (!defaultView) return;
    const center = defaultView.getCenter(new THREE.Vector3());
    const size = defaultView.getSize(new THREE.Vector3());
    const radius = Math.max(size.length() / 2, 5);
    if (projection === 'orthographic') {
      const halfH = Math.max(size.z / 2, size.x / 2 / aspect(), 5) * 1.1;
      orthographic.top = halfH;
      orthographic.bottom = -halfH;
      orthographic.left = -halfH * aspect();
      orthographic.right = halfH * aspect();
      orthographic.zoom = 1;
      // 正上方俯視：稍微往 +z 偏，畫面上方對應 Layout 的上方（y 小），x 向右
      orthographic.position.set(center.x, center.y + radius * 4, center.z + 0.001);
      orthographic.updateProjectionMatrix();
    } else {
      const fov = THREE.MathUtils.degToRad(perspective.fov);
      const dist = radius / Math.sin(Math.min(fov, fov * aspect()) / 2);
      const dir = new THREE.Vector3(Math.SQRT1_2 * 0.5, Math.SQRT1_2, Math.SQRT1_2 * 0.866).normalize(); // 斜上方 45 度，從右前方看
      perspective.position.copy(center).addScaledVector(dir, dist);
      perspective.near = Math.max(0.1, dist / 1000);
      perspective.far = dist * 20;
      perspective.updateProjectionMatrix();
    }
    controls.target.copy(center);
    controls.update();
  }

  /** 切換投影：perspective（斜視）或 orthographic（俯視）。 */
  function setProjection(p) {
    projection = p;
    camera = p === 'orthographic' ? orthographic : perspective;
    controls.object = camera;
    resize();
    resetView();
  }

  /** 相機轉向元素：目標移到元素中心，保持目前的方向，拉近到能看清楚的距離。 */
  function focus(id) {
    const item = items.get(id);
    if (!item) return;
    const target = item.car && item.car.visible ? item.car : item.group;
    const b = new THREE.Box3().expandByObject(target);
    if (b.isEmpty()) return;
    const center = b.getCenter(new THREE.Vector3());
    const size = Math.max(b.getSize(new THREE.Vector3()).length(), 4);
    const dir = camera.position.clone().sub(controls.target).normalize();
    controls.target.copy(center);
    camera.position.copy(center).addScaledVector(dir, Math.max(size * 3, 15));
    controls.update();
  }

  /** 只顯示 visibleFloor 這一層（null＝全部顯示）。電梯在服務的樓層中有這一層時顯示。 */
  function showOnlyFloor(visibleFloor) {
    for (const item of items.values()) {
      const e = item.data;
      item.group.visible = !visibleFloor || (e.type === 'elevator' ? (e.servedFloors || []).includes(visibleFloor) : e.floor === visibleFloor);
    }
    slabs.children.forEach((o) => { o.visible = !visibleFloor || o.userData.floor === visibleFloor; });
  }

  const raycaster = new THREE.Raycaster();

  function ndc(ev) {
    const rect = renderer.domElement.getBoundingClientRect();
    return new THREE.Vector2(((ev.clientX - rect.left) / rect.width) * 2 - 1, -((ev.clientY - rect.top) / rect.height) * 2 + 1);
  }

  function visible(o) {
    for (let x = o; x; x = x.parent) if (!x.visible) return false; // 透明材質的點選範圍（料架、文字）仍可點選
    return true;
  }

  /** 滑鼠下的物件（只看看得到的）：objects 為要測試的物件。 */
  function hitAt(ev, objects) {
    raycaster.setFromCamera(ndc(ev), camera);
    return raycaster.intersectObjects(objects, true).filter((h) => visible(h.object));
  }

  /** 滑鼠下的元素（輔助的區域與導軌可以略過）；傳回 { item, hit }。 */
  function elementAt(ev, { skipAux = true } = {}) {
    for (const hit of hitAt(ev, root.children)) {
      let o = hit.object;
      while (o && !o.userData.id) o = o.parent;
      if (!o) continue;
      const item = items.get(o.userData.id);
      if (!item) continue;
      if (skipAux && (item.data.type === 'area' || item.data.type === 'rail' || item.data.type === 'fence')) continue;
      return { item, hit };
    }
    return null;
  }

  /** 滑鼠下的樓板（樓層名稱）。 */
  function slabAt(ev) {
    for (const hit of hitAt(ev, slabs.children)) if (hit.object.userData.floor) return hit.object.userData.floor;
    return null;
  }

  /** 滑鼠投影到高度 elevation 的水平面上的 Layout 座標 { x, y }；平行於視線時為 null。 */
  function projectToPlane(ev, elevation) {
    raycaster.setFromCamera(ndc(ev), camera);
    const p = new THREE.Vector3();
    return raycaster.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 1, 0), -elevation), p) ? { x: p.x, y: p.z } : null;
  }

  /** 滑鼠投影到通過 point、面向相機的垂直面上的高度（世界座標 y）。 */
  function projectToVertical(ev, point) {
    raycaster.setFromCamera(ndc(ev), camera);
    const n = camera.position.clone().sub(point).setY(0);
    if (n.lengthSq() < 1e-9) n.set(0, 0, 1);
    const p = new THREE.Vector3();
    return raycaster.ray.intersectPlane(new THREE.Plane().setFromNormalAndCoplanarPoint(n.normalize(), point), p) ? p.y : null;
  }

  /** 某個位置每像素對應的公尺數（把手保持固定螢幕大小用）。 */
  function metersPerPixel(position) {
    const h = view.clientHeight || 1;
    if (camera.isOrthographicCamera) return (camera.top - camera.bottom) / camera.zoom / h;
    const dist = camera.position.distanceTo(position);
    return (2 * dist * Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2)) / h;
  }

  function resize() {
    const w = view.clientWidth || 1;
    const h = view.clientHeight || 1;
    renderer.setSize(w, h);
    labels.setSize(w, h);
    perspective.aspect = w / h;
    perspective.updateProjectionMatrix();
    const halfH = (orthographic.top - orthographic.bottom) / 2;
    orthographic.left = -halfH * (w / h);
    orthographic.right = halfH * (w / h);
    orthographic.updateProjectionMatrix();
  }
  new ResizeObserver(resize).observe(view);
  resize();

  renderer.domElement.addEventListener('webglcontextlost', (ev) => {
    ev.preventDefault();
    post({ kind: 'error', message: 'WebGL 中斷（顯示卡驅動程式重設或資源不足）；請關閉後重新開啟' });
  });

  // 現場擺設的小燈（ADR-0032）：每約 0.2 秒隨機切換一部分，和回放的播放、暫停無關
  let lastBlink = 0;
  frameHooks.push(() => {
    const now = performance.now();
    if (blinkers.size === 0 || now - lastBlink < 200) return;
    lastBlink = now;
    for (const m of blinkers) {
      const { on, lit } = m.userData.blink;
      for (let i = 0; i < lit.length; i++) {
        if (Math.random() >= 0.25) continue;
        lit[i] = !lit[i];
        m.setColorAt(i, lit[i] ? on[i] : ledOff);
      }
      m.instanceColor.needsUpdate = true;
    }
  });

  renderer.setAnimationLoop(() => {
    controls.update();
    for (const f of frameHooks) f();
    renderer.render(scene, camera);
    labels.render(scene, camera);
  });

  return {
    scene, renderer, controls, items, get root() { return root; }, get camera() { return camera; },
    get floors() { return floors; }, get floorList() { return floorList; },
    elevationOf, baseOf, deckElevation, get bounds() { return defaultView; }, loadScene, patch, resetView, setProjection, focus, showOnlyFloor,
    hitAt, elementAt, slabAt, projectToPlane, projectToVertical, metersPerPixel, onFrame: (f) => frameHooks.push(f),
  };
}
