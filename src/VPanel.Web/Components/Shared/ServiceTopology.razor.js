// Canvas of ServiceTopology.razor: draws the graph computed on the server and handles pan, zoom, drag and selection in the browser.
// Boundaries and nodes are HTML elements inside a scaled "world"; links are SVG paths between them.

const SVG = "http://www.w3.org/2000/svg";
const MIN_ZOOM = 0.2, MAX_ZOOM = 2;
const DRAG_THRESHOLD = 4;
let instances = 0;

export function create(root, dotnet, sizes) {
    return new Canvas(root, dotnet, sizes);
}

function element(tag, className, text) {
    const el = document.createElement(tag);
    if (className) el.className = className;
    if (text !== undefined && text !== null) el.textContent = text; // names come from compose files: never as HTML
    return el;
}

function svg(tag, attributes) {
    const el = document.createElementNS(SVG, tag);
    for (const [k, v] of Object.entries(attributes ?? {})) el.setAttribute(k, v);
    return el;
}

const intersects = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

class Canvas {
    constructor(root, dotnet, sizes) {
        this.root = root;
        this.dotnet = dotnet;
        this.sizes = sizes;
        this.uid = `vp-topo-${++instances}`;
        this.view = { x: 0, y: 0, k: 1 };
        this.moved = false; // the user panned or zoomed: keep that view when the size or the data changes
        this.nodes = new Map();
        this.groups = [];
        this.edges = [];
        this.pointers = new Map();

        this.world = element("div", "vp-topo-world");
        this.groupLayer = element("div");
        this.nodeLayer = element("div");
        this.svg = svg("svg", { class: "vp-topo-edges" });
        this.world.append(this.groupLayer, this.svg, this.nodeLayer);
        root.replaceChildren(this.world);

        this.abort = new AbortController();
        const on = (type, handler, options) => root.addEventListener(type, handler, { signal: this.abort.signal, ...options });
        on("pointerdown", e => this.pointerDown(e));
        on("pointermove", e => this.pointerMove(e));
        on("pointerup", e => this.pointerUp(e));
        on("pointercancel", e => this.pointerUp(e));
        on("wheel", e => this.wheel(e), { passive: false });
        on("keydown", e => { if (e.key === "Escape") this.select(null); });
        on("focusin", e => { if (e.target.matches(":focus-visible")) this.reveal(e.target.dataset.id); });
        // Focusing a node outside the frame makes the browser scroll it; the view is moved by the transform only.
        on("scroll", () => { root.scrollLeft = 0; root.scrollTop = 0; });

        // The diagram may start in a hidden tab, without a size.
        this.resize = new ResizeObserver(() => { if (!this.moved) this.fit(); });
        this.resize.observe(root);
    }

    dispose() {
        this.abort.abort();
        this.resize.disconnect();
        this.root.replaceChildren();
    }

    // ---- data -----------------------------------------------------------------------------------------------------

    render(view, storageKey) {
        if (this.storageKey !== storageKey) this.moved = false;
        const before = [...this.nodes.keys()].join();
        this.storageKey = storageKey;
        this.graph = view.graph;
        this.states = view.states;

        this.nodes = new Map(view.graph.nodes.map(n => [n.id, { data: n, x: n.x, y: n.y, w: this.sizes.nodeWidth, h: this.sizes.nodeHeight }]));
        this.groups = view.graph.groups.map(g => ({ data: g, members: [...this.nodes.values()].filter(n => n.data.groupId === g.id) }));
        this.edges = view.graph.edges.map(e => ({ data: e, from: this.nodes.get(e.from), to: this.nodes.get(e.to) }));
        this.restore();
        this.build();

        if (this.selected && !this.nodes.has(this.selected)) this.select(null);
        else this.highlight();
        if (!this.moved || before !== [...this.nodes.keys()].join()) this.fit();
    }

    /** Applies the positions remembered in this browser; services added since then keep their computed place, moved down if taken. */
    restore() {
        let saved;
        try { saved = JSON.parse(window.vpanel.getPref(this.storageKey) ?? "null"); } catch { saved = null; }
        if (!saved || typeof saved !== "object") return;
        const placed = [], added = [];
        for (const [id, node] of this.nodes) {
            const p = saved[id];
            if (Array.isArray(p) && Number.isFinite(p[0]) && Number.isFinite(p[1])) {
                [node.x, node.y] = p;
                placed.push(node);
            } else added.push(node);
        }
        for (const node of added) {
            while (placed.some(p => intersects(node, p))) node.y += this.sizes.nodeHeight / 2;
            placed.push(node);
        }
        // Boundaries must never overlap: when the services changed so much that they do, start over.
        if (this.boundariesClash()) this.autoLayout();
    }

    save() {
        const positions = Object.fromEntries([...this.nodes].map(([id, n]) => [id, [Math.round(n.x), Math.round(n.y)]]));
        window.vpanel.setPref(this.storageKey, JSON.stringify(positions));
    }

    autoLayout() {
        for (const n of this.nodes.values()) { n.x = n.data.x; n.y = n.data.y; }
    }

    reset() {
        if (!this.graph) return;
        window.vpanel.setPref(this.storageKey, "null");
        this.autoLayout();
        this.update();
        this.fit();
    }

    // ---- drawing --------------------------------------------------------------------------------------------------

    build() {
        this.groupLayer.replaceChildren(...this.groups.map(g => {
            g.el = element("div", `vp-topo-group vp-topo-group-${g.data.kind.toLowerCase()}`);
            const header = element("div", "vp-topo-group-header");
            header.append(element("span", "vp-topo-group-kind", g.data.kind === "Infra" ? "Shared infrastructure" : "App"),
                element("b", "", g.data.title), element("span", "vp-topo-sub", g.data.subtitle));
            header.group = g;
            g.el.append(header);
            return g.el;
        }));

        this.nodeLayer.replaceChildren(...[...this.nodes.values()].map(n => {
            const d = n.data;
            n.el = element("button", `vp-topo-node vp-topo-node-${d.kind.toLowerCase()}${d.used ? "" : " vp-topo-unused"}`);
            n.el.type = "button";
            n.el.dataset.id = d.id;
            n.el.style.width = `${n.w}px`;
            n.el.style.height = `${n.h}px`;
            const title = element("span", "vp-topo-name");
            const state = this.states?.[d.id];
            if (state) {
                const dot = element("i", `vp-topo-dot vp-topo-${state.tone.toLowerCase()}`);
                title.append(dot);
            }
            title.append(element("b", "", d.name));
            n.el.append(title, element("span", "vp-topo-sub vp-mono", this.subtitle(d)));
            const footer = state?.text ?? (d.ports.length ? `ports ${d.ports.join(", ")}` : null);
            if (footer) n.el.append(element("span", "vp-topo-sub", footer));
            // Being on the shared network without a link: worth knowing, but no proof of use.
            const infraLink = this.edges.some(e => (e.from === n && e.to.data.groupId === "infra") || (e.to === n && e.from.data.groupId === "infra"));
            if (d.groupId === "app" && d.onSharedNetwork && !infraLink) {
                const badge = element("span", "vp-topo-badge", "shared network");
                badge.title = "Joins the shared network, but no use of a shared service was found in its configuration.";
                n.el.append(badge);
            }
            n.el.title = [d.name, d.image, state?.text].filter(Boolean).join("\n");
            // Keyboard only: a mouse click is handled on pointerup, to tell it from a drag.
            n.el.addEventListener("click", e => { if (e.detail === 0) this.select(d.id); });
            return n.el;
        }));

        const defs = svg("defs");
        for (const kind of ["route", "connects", "dependson", "warning"]) {
            const marker = svg("marker", { id: `${this.uid}-${kind}`, viewBox: "0 0 8 8", refX: 7, refY: 4, markerWidth: 8, markerHeight: 8, markerUnits: "userSpaceOnUse", orient: "auto-start-reverse" });
            marker.append(svg("path", { d: "M0 0 L8 4 L0 8 z", class: `vp-topo-arrow-${kind}` }));
            defs.append(marker);
        }
        this.svg.replaceChildren(defs, ...this.edges.map(e => {
            const d = e.data;
            const kind = d.warning ? "warning" : d.kind.toLowerCase();
            e.el = svg("g", { class: `vp-topo-edge vp-topo-edge-${kind}${d.pending ? " vp-topo-edge-pending" : ""}${e.from.data.used && e.to.data.used ? "" : " vp-topo-unused"}` });
            e.path = svg("path", { "marker-end": `url(#${this.uid}-${kind})` });
            e.hit = svg("path", { class: "vp-topo-hit" });
            const title = svg("title");
            title.textContent = [`${e.from.data.name} → ${e.to.data.name}`, ...d.reasons, d.warning].filter(Boolean).join("\n");
            e.el.append(title, e.path, e.hit);
            if (d.label) {
                e.label = svg("text");
                e.label.textContent = d.label;
                e.el.append(e.label);
            }
            return e.el;
        }));
        this.update();
    }

    subtitle(node) {
        if (node.kind === "Internet") return "visitors";
        if (node.kind === "ExternalProxy") return "not managed by v-panel";
        return node.image ?? "";
    }

    update() {
        for (const n of this.nodes.values()) n.el.style.transform = `translate(${n.x}px, ${n.y}px)`;
        for (const g of this.groups) {
            const b = this.boundary(g);
            g.el.style.transform = `translate(${b.x}px, ${b.y}px)`;
            g.el.style.width = `${b.w}px`;
            g.el.style.height = `${b.h}px`;
        }
        this.routeEdges();
    }

    boundary(group) {
        const { groupPadding: pad, groupHeader: header } = this.sizes;
        const box = this.bounds(group.members);
        return { x: box.x - pad, y: box.y - header - pad / 2, w: box.w + 2 * pad, h: box.h + header + pad * 1.5 };
    }

    bounds(boxes) {
        const x = Math.min(...boxes.map(b => b.x)), y = Math.min(...boxes.map(b => b.y));
        return { x, y, w: Math.max(...boxes.map(b => b.x + b.w)) - x, h: Math.max(...boxes.map(b => b.y + b.h)) - y };
    }

    boundariesClash() {
        const boxes = [...this.groups.map(g => this.boundary(g)), ...[...this.nodes.values()].filter(n => !n.data.groupId)];
        return boxes.some((a, i) => boxes.slice(i + 1).some(b => intersects(a, b)));
    }

    // ---- links ----------------------------------------------------------------------------------------------------

    /**
     * Direct curve when it crosses no other node, else a detour around them: a link passing behind a node would look like a link of
     * that node. Ends on the same side of a node are spread out.
     */
    routeEdges() {
        const all = [...this.nodes.values()];
        const ports = new Map();
        const addPort = (node, side, edge, other) => {
            const key = `${node.data.id}|${side}`;
            if (!ports.has(key)) ports.set(key, []);
            ports.get(key).push({ edge, other });
        };
        const lanes = { bottom: 0, top: 0 };
        for (const e of this.edges) {
            let best = null;
            for (const route of this.routes(e.from, e.to)) {
                const points = this.sample(this.path(e, route, 0.5, 0.5, 0));
                const crossed = all.filter(n => points.some(p => {
                    // Its own two nodes may be touched, but not crossed.
                    const m = n === e.from || n === e.to ? -4 : 6;
                    return p.x > n.x - m && p.x < n.x + n.w + m && p.y > n.y - m && p.y < n.y + n.h + m;
                })).length;
                if (!best || crossed < best.crossed) best = { route, crossed };
                if (crossed === 0) break;
            }
            e.route = best.route;
            e.lane = e.route.lane ? lanes[e.route.lane]++ : 0;
            addPort(e.from, e.route.from, e, e.to);
            addPort(e.to, e.route.to, e, e.from);
        }
        const slots = new Map();
        for (const [key, list] of ports) {
            const horizontal = key.endsWith("|top") || key.endsWith("|bottom");
            list.sort((a, b) => horizontal ? a.other.x - b.other.x : a.other.y - b.other.y);
            list.forEach((p, i) => slots.set(`${key}|${this.edges.indexOf(p.edge)}`, (i + 1) / (list.length + 1)));
        }
        this.edges.forEach((e, i) => {
            const at = (node, side) => slots.get(`${node.data.id}|${side}|${i}`);
            const segments = this.path(e, e.route, at(e.from, e.route.from), at(e.to, e.route.to), e.lane);
            const d = segments.map((s, n) => (n === 0 ? `M${s.from.x} ${s.from.y} ` : "")
                + (s.c1 ? `C${s.c1.x} ${s.c1.y} ${s.c2.x} ${s.c2.y} ${s.to.x} ${s.to.y}` : `L${s.to.x} ${s.to.y}`)).join(" ");
            e.path.setAttribute("d", d);
            e.hit.setAttribute("d", d);
            if (e.label) {
                const points = this.sample(segments), middle = points[Math.floor(points.length / 2)];
                e.label.setAttribute("x", middle.x);
                e.label.setAttribute("y", middle.y - 7);
            }
        });
    }

    /** Ways to draw a link, simplest first: direct, then along a lane below or above, leaving and entering by the lane's side or a column gap. */
    *routes(a, b) {
        yield this.direct(a, b);
        for (const lane of ["bottom", "top"]) {
            yield { lane, from: lane, to: lane };
            for (const side of ["left", "right"]) {
                yield { lane, from: side, to: lane };
                yield { lane, from: lane, to: side };
            }
            for (const from of ["left", "right"]) for (const to of ["left", "right"]) yield { lane, from, to };
        }
    }

    direct(a, b) {
        if (b.x >= a.x + a.w + 10) return { from: "right", to: "left" };
        if (a.x >= b.x + b.w + 10) return { from: "left", to: "right" };
        return b.y >= a.y ? { from: "bottom", to: "top" } : { from: "top", to: "bottom" };
    }

    /** Segments (lines, or curves with control points) from one side of a node to a side of another. */
    path(edge, { from: fromSide, to: toSide, lane }, fromSlot, toSlot, index) {
        const point = (n, side, slot) => side === "left" || side === "right"
            ? { x: side === "left" ? n.x : n.x + n.w, y: n.y + n.h * slot }
            : { x: n.x + n.w * slot, y: side === "top" ? n.y : n.y + n.h };
        const s = point(edge.from, fromSide, fromSlot), t = point(edge.to, toSide, toSlot);

        if (lane) {
            const spread = index % 5, gap = 16 + spread * 5;
            const turn = (p, side) => side === "left" ? p.x - gap : side === "right" ? p.x + gap : p.x;
            const sx = turn(s, fromSide), tx = turn(t, toSide), left = Math.min(sx, tx) - 10, right = Math.max(sx, tx) + 10;
            const between = [edge.from, edge.to, ...[...this.nodes.values()].filter(n => n.x < right && n.x + n.w > left)];
            const y = lane === "bottom" ? Math.max(...between.map(n => n.y + n.h)) + 14 + spread * 7 : Math.min(...between.map(n => n.y)) - 14 - spread * 7;
            return this.rounded([s, { x: sx, y: s.y }, { x: sx, y }, { x: tx, y }, { x: tx, y: t.y }, t]);
        }
        const horizontal = fromSide === "left" || fromSide === "right";
        const bend = Math.max(30, Math.min(120, Math.abs(horizontal ? t.x - s.x : t.y - s.y) / 2));
        const out = (p, side) => ({ x: p.x + (side === "right" ? bend : side === "left" ? -bend : 0), y: p.y + (side === "bottom" ? bend : side === "top" ? -bend : 0) });
        return [{ from: s, c1: out(s, fromSide), c2: out(t, toSide), to: t }];
    }

    /** Polyline with rounded corners. */
    rounded(points) {
        points = points.filter((p, i) => i === 0 || p.x !== points[i - 1].x || p.y !== points[i - 1].y);
        const toward = (a, b, d) => { const l = Math.hypot(b.x - a.x, b.y - a.y); return { x: a.x + (b.x - a.x) * d / l, y: a.y + (b.y - a.y) * d / l }; };
        const segments = [];
        let at = points[0];
        for (let i = 1; i < points.length - 1; i++) {
            const corner = points[i], before = points[i - 1], after = points[i + 1];
            const r = Math.min(9, Math.hypot(corner.x - before.x, corner.y - before.y) / 2, Math.hypot(after.x - corner.x, after.y - corner.y) / 2);
            const start = toward(corner, before, r), end = toward(corner, after, r);
            segments.push({ from: at, to: start }, { from: start, c1: corner, c2: corner, to: end });
            at = end;
        }
        segments.push({ from: at, to: points[points.length - 1] });
        return segments;
    }

    sample(segments) {
        const points = [];
        for (const s of segments) {
            const steps = Math.max(2, Math.ceil(Math.hypot(s.to.x - s.from.x, s.to.y - s.from.y) / 15));
            for (let i = 0; i <= steps; i++) {
                const t = i / steps, u = 1 - t;
                points.push(s.c1
                    ? { x: u ** 3 * s.from.x + 3 * u * u * t * s.c1.x + 3 * u * t * t * s.c2.x + t ** 3 * s.to.x, y: u ** 3 * s.from.y + 3 * u * u * t * s.c1.y + 3 * u * t * t * s.c2.y + t ** 3 * s.to.y }
                    : { x: u * s.from.x + t * s.to.x, y: u * s.from.y + t * s.to.y });
            }
        }
        return points;
    }

    // ---- selection ------------------------------------------------------------------------------------------------

    select(id) {
        id ??= null;
        if (this.selected === id) return;
        this.selected = id;
        this.highlight();
        if (id) this.reveal(id);
        this.dotnet.invokeMethodAsync("OnSelected", id).catch(() => { /* circuit gone */ });
    }

    highlight() {
        const linked = new Set([this.selected]);
        for (const e of this.edges) {
            const on = this.selected && (e.data.from === this.selected || e.data.to === this.selected);
            e.el.classList.toggle("vp-topo-on", !!on);
            if (on) { linked.add(e.data.from); linked.add(e.data.to); }
        }
        for (const [id, n] of this.nodes) {
            n.el.classList.toggle("vp-topo-selected", id === this.selected);
            n.el.setAttribute("aria-pressed", id === this.selected);
            n.el.classList.toggle("vp-topo-on", linked.has(id));
        }
        this.root.classList.toggle("vp-topo-focus", !!this.selected);
    }

    // ---- view -----------------------------------------------------------------------------------------------------

    apply() {
        this.world.style.transform = `translate(${this.view.x}px, ${this.view.y}px) scale(${this.view.k})`;
        this.root.style.backgroundSize = `${22 * this.view.k}px ${22 * this.view.k}px`;
        this.root.style.backgroundPosition = `${this.view.x}px ${this.view.y}px`;
    }

    fit() {
        const { clientWidth: w, clientHeight: h } = this.root;
        if (!w || !h || !this.nodes.size) return;
        const boxes = [...this.nodes.values(), ...this.groups.map(g => this.boundary(g))];
        const b = this.bounds(boxes), margin = 24;
        // Small screens: stay readable and start at the left instead of showing everything.
        const k = Math.min(1, Math.max(0.45, Math.min((w - 2 * margin) / b.w, (h - 2 * margin) / b.h)));
        this.view = {
            k,
            x: b.w * k > w - 2 * margin + 1 ? margin - b.x * k : (w - b.w * k) / 2 - b.x * k,
            y: b.h * k > h - 2 * margin + 1 ? margin - b.y * k : (h - b.h * k) / 2 - b.y * k,
        };
        this.moved = false;
        this.apply();
    }

    zoom(factor, cx = this.root.clientWidth / 2, cy = this.root.clientHeight / 2) {
        const k = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, this.view.k * factor)), f = k / this.view.k;
        this.view = { k, x: cx - (cx - this.view.x) * f, y: cy - (cy - this.view.y) * f };
        this.moved = true;
        this.apply();
    }

    /** Pans just enough to show a node, clear of the details panel on wide screens. */
    reveal(id) {
        const n = this.nodes.get(id);
        if (!n || !this.root.clientWidth) return;
        const { x, y, k } = this.view, margin = 16;
        const right = this.root.clientWidth - margin - (this.root.clientWidth > 760 ? 320 : 0), bottom = this.root.clientHeight - margin;
        const shift = (start, size, low, high) => start < low ? low - start : start + size > high ? Math.max(high - start - size, low - start) : 0;
        const dx = shift(x + n.x * k, n.w * k, margin, right), dy = shift(y + n.y * k, n.h * k, margin, bottom);
        if (!dx && !dy) return;
        this.view = { k, x: x + dx, y: y + dy };
        this.moved = true;
        this.apply();
    }

    // ---- pointer --------------------------------------------------------------------------------------------------

    wheel(e) {
        if (!e.ctrlKey && !e.metaKey) return; // plain scrolling moves the page
        e.preventDefault();
        const r = this.root.getBoundingClientRect();
        this.zoom(Math.exp(-Math.max(-60, Math.min(60, e.deltaY)) * 0.005), e.clientX - r.left, e.clientY - r.top);
    }

    pointerDown(e) {
        if (e.button !== 0) return;
        this.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (this.pointers.size === 2) {
            this.finishDrag();
            this.drag = null;
            this.pinch = this.pinchState();
            return;
        }
        const node = this.nodes.get(e.target.closest(".vp-topo-node")?.dataset.id);
        const group = e.target.closest(".vp-topo-group-header")?.group;
        const targets = node ? [node] : group ? group.members : null;
        this.drag = {
            node, targets, startX: e.clientX, startY: e.clientY, view: { ...this.view }, active: false,
            origin: targets?.map(t => ({ x: t.x, y: t.y })), offset: { x: 0, y: 0 },
        };
    }

    pointerMove(e) {
        const p = this.pointers.get(e.pointerId);
        if (!p) return;
        p.x = e.clientX;
        p.y = e.clientY;
        if (this.pinch && this.pointers.size === 2) {
            const now = this.pinchState();
            this.view.x += now.x - this.pinch.x;
            this.view.y += now.y - this.pinch.y;
            this.zoom(now.d / this.pinch.d, now.x, now.y);
            this.pinch = now;
            return;
        }
        const d = this.drag;
        if (!d) return;
        const dx = e.clientX - d.startX, dy = e.clientY - d.startY;
        if (!d.active) {
            if (Math.hypot(dx, dy) < DRAG_THRESHOLD) return;
            d.active = true;
            this.root.setPointerCapture(e.pointerId); // not earlier: it would retarget plain clicks
            this.root.classList.add("vp-topo-dragging");
        }
        if (!d.targets) {
            this.view = { ...this.view, x: d.view.x + dx, y: d.view.y + dy };
            this.moved = true;
            this.apply();
            return;
        }
        // Boundaries may not overlap: slide along the other one by trying each axis alone.
        const wanted = { x: dx / this.view.k, y: dy / this.view.k };
        for (const o of [wanted, { x: wanted.x, y: d.offset.y }, { x: d.offset.x, y: wanted.y }, d.offset]) {
            d.targets.forEach((t, i) => { t.x = d.origin[i].x + o.x; t.y = d.origin[i].y + o.y; });
            if (o === d.offset || !this.boundariesClash()) { d.offset = o; break; }
        }
        this.update();
    }

    pointerUp(e) {
        if (!this.pointers.delete(e.pointerId)) return;
        if (this.pinch) {
            if (this.pointers.size < 2) this.pinch = null;
            return;
        }
        const d = this.drag;
        this.finishDrag();
        this.drag = null;
        if (d && !d.active && e.type === "pointerup") this.select(d.node?.data.id ?? null);
    }

    finishDrag() {
        this.root.classList.remove("vp-topo-dragging");
        if (!this.drag?.active || !this.drag.targets) return;
        this.moved = true; // keep the view the user is working in
        this.save();
    }

    pinchState() {
        const [a, b] = [...this.pointers.values()], r = this.root.getBoundingClientRect();
        return { x: (a.x + b.x) / 2 - r.left, y: (a.y + b.y) / 2 - r.top, d: Math.max(1, Math.hypot(a.x - b.x, a.y - b.y)) };
    }
}
