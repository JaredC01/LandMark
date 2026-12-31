// LandMark's KWin bridge. LandMark loads this script into KWin over D-Bus (it fills in SERVICE first).
// It reports windows that could be EVE clients to LandMark, and carries out LandMark's commands, which it
// fetches with a long poll ("Next"): KWin scripts can call D-Bus but can't be called.
// Every value crosses D-Bus as one JSON string.

const SERVICE = "%SERVICE%";
const PATH = "/LandMark";
const IFACE = "io.github.landmark.Bridge";

/** Ids of the windows LandMark has been told about. */
const reported = {};

function send(method, value) {
    callDBus(SERVICE, PATH, IFACE, method, JSON.stringify(value));
}

function rectOf(g) {
    return [g.x, g.y, g.width, g.height];
}

function idOf(w) {
    return String(w.internalId);
}

/** 0 when there's no window, or when KWin doesn't know its process (it says -1). */
function pidOf(w) {
    return w && w.pid > 0 ? w.pid : 0;
}

/** Windows that could be EVE clients: Steam games (Proton), Wine's exefile.exe, or a title starting "EVE". */
/** The window's own title. KWin's "caption" can carry suffixes it adds, like " (Not Responding)" or " <2>". */
function titleOf(w) {
    return String((w.captionNormal !== undefined ? w.captionNormal : w.caption) || "");
}

function relevant(w) {
    if (!w.normalWindow) return false;
    const cls = String(w.resourceClass || "");
    return cls.indexOf("steam_app_") === 0 || /exefile/i.test(cls) || titleOf(w).indexOf("EVE") === 0;
}

function info(w) {
    return {
        id: idOf(w),
        pid: pidOf(w),
        cls: String(w.resourceClass || ""),
        title: titleOf(w),
        frame: rectOf(w.frameGeometry),
        client: rectOf(w.clientGeometry),
        min: !!w.minimized,
        full: !!w.fullScreen,
        max: w.maximizeMode || 0,
    };
}

function report(w) {
    const id = idOf(w);
    if (relevant(w)) {
        reported[id] = true;
        send("Window", info(w));
    } else if (reported[id]) {
        delete reported[id];
        send("Gone", id);
    }
}

// Combat-alert overlays: title -> [x, y, width, height] last asked for.
const overlays = {};
// Dark covers over a side with nobody to show: title -> true. They stay among the normal windows.
const covers = {};
// Overlays LandMark keeps drawn but invisible (the pre-drawn stack names): title -> false.
const overlayShown = {};

function overlayByTitle(title) {
    const all = workspace.windowList();
    for (let i = 0; i < all.length; i++) if (titleOf(all[i]) === title) return all[i];
    return null;
}

function setOverlayShown(title, shown) {
    overlayShown[title] = shown;
    const o = overlayByTitle(title);
    if (o) o.opacity = shown ? 1 : 0;
}

// Kept above normal windows, out of the task bar and window switcher, and at its spot. A new overlay
// moves itself once after it appears (its toolkit's own idea of where it goes), so it's held there.
const held = {};
function placeOverlay(o) {
    const r = overlays[titleOf(o)];
    if (!r) return;
    o.opacity = overlayShown[titleOf(o)] === false ? 0 : 1;
    o.keepAbove = !covers[titleOf(o)];
    o.skipTaskbar = true;
    o.skipSwitcher = true;
    o.skipPager = true;
    const id = idOf(o);
    if (!held[id]) {
        held[id] = true;
        o.frameGeometryChanged.connect(function () { placeOverlay(o); });
    }
    // Twice at most: resizing a small new window keeps its center (it grows from 200x200 around it), so the
    // first try can land off by half the growth; the second, from the full size, lands exactly.
    for (let i = 0; i < 2; i++) {
        const f = o.frameGeometry;
        // Within a pixel counts as there (KWin can round at fractional scales); a strict test could loop.
        if (Math.abs(f.x - r[0]) <= 1 && Math.abs(f.y - r[1]) <= 1 && Math.abs(f.width - r[2]) <= 1 && Math.abs(f.height - r[3]) <= 1) break;
        o.frameGeometry = { x: r[0], y: r[1], width: r[2], height: r[3] };
    }
}

function hook(w) {
    const r = function () { report(w); };
    w.captionChanged.connect(r);
    w.frameGeometryChanged.connect(r);
    w.minimizedChanged.connect(r);
    w.fullScreenChanged.connect(r);
    w.maximizedChanged.connect(r);
    report(w);
}

function screens() {
    const list = [];
    const all = workspace.screens;
    for (let i = 0; i < all.length; i++) {
        const o = all[i];
        const work = workspace.clientArea(KWin.MaximizeArea, o, workspace.currentDesktop);
        list.push({
            name: String(o.name || ""),
            make: String(o.manufacturer || ""),
            model: String(o.model || ""),
            serial: String(o.serialNumber || ""),
            bounds: rectOf(o.geometry),
            work: rectOf(work),
            scale: o.devicePixelRatio || 1,
        });
    }
    return list;
}

function find(id) {
    const all = workspace.windowList();
    for (let i = 0; i < all.length; i++)
        if (idOf(all[i]) === id) return all[i];
    return null;
}

function onCurrentDesktop(w) {
    if (w.onAllDesktops) return true;
    const cur = workspace.currentDesktop;
    const ds = w.desktops || [];
    for (let i = 0; i < ds.length; i++)
        if (ds[i] === cur || (cur && ds[i].id === cur.id)) return true;
    return false;
}

// Send the bottom-to-top order once, retaining positions for non-covering windows.
function stacking() {
    const out = [];
    const stack = workspace.stackingOrder;
    for (let i = 0; i < stack.length; i++) {
        const o = stack[i];
        out.push({ id: idOf(o) });
        if (o.minimized || o.keepAbove || !(o.normalWindow || o.dialog)) continue;
        if (o.opacity !== undefined && o.opacity < 0.5) continue;
        if (!onCurrentDesktop(o)) continue;
        out[i] = { id: idOf(o), pid: pidOf(o), frame: rectOf(o.frameGeometry), cls: String(o.resourceClass || ""), title: titleOf(o) };
    }
    return out;
}

function state() {
    const windows = [];
    const all = workspace.windowList();
    for (let i = 0; i < all.length; i++)
        if (relevant(all[i])) windows.push(info(all[i]));
    const a = workspace.activeWindow;
    const c = workspace.cursorPos;
    return { windows: windows, screens: screens(), active: pidOf(a), cursor: [c.x, c.y] };
}

/** Sides that come forward together (smallest first): the one the pointer is over gets the focus, the others go in "with", largest first. */
function pickSide(c) {
    const p = workspace.cursorPos;
    for (let i = 0; i < c.sides.length; i++) {
        const s = c.sides[i];
        if (p.x < s[1] || p.y < s[2] || p.x >= s[1] + s[3] || p.y >= s[2] + s[4]) continue;
        if (!find(s[0])) continue;   // just closed
        if (s[0] === c.id) return;
        c.with = c.sides.map(function (o) { return o[0]; }).reverse().filter(function (id) { return id !== s[0]; });
        c.id = s[0];
        return;
    }
}

function run(c) {
    if (c.sides) pickSide(c);
    const w = c.id ? find(c.id) : null;
    switch (c.op) {
        case "move":
            if (!w) break;
            if (w.maximizeMode) w.setMaximize(false, false);
            // KWin won't resize a full-screen window. Wine marks a Fixed Window client that covers a display as
            // full screen, and marks it again if the new frame still covers one.
            if (w.fullScreen) w.fullScreen = false;
            w.frameGeometry = { x: c.r[0], y: c.r[1], width: c.r[2], height: c.r[3] };
            break;
        case "minimize":
            if (w) w.minimized = !!c.v;
            break;
        case "putAway":
            // Behind its stack's front. Not if the user went to it just now.
            if (w && w !== workspace.activeWindow) w.minimized = true;
            break;
        case "raiseActive": {
            const a = workspace.activeWindow;
            if (a && !a.minimized && relevant(a) && workspace.raiseWindow) workspace.raiseWindow(a);
            break;
        }
        case "unmaximize":
            if (w) w.setMaximize(false, false);
            break;
        case "raise":
            if (w && workspace.raiseWindow) workspace.raiseWindow(w);
            break;
        case "focus":
            // A change of stack names rides along, so the clients and their names change in one frame.
            if (c.hide) for (let i = 0; i < c.hide.length; i++) setOverlayShown(c.hide[i], false);
            // From the back: the covers over sides with nobody, the clients on the monitor's other sides, the client that
            // gets focus. One stack's spot can lie inside another's, and the client in use is never under the rest.
            if (c.covers) for (let i = 0; i < c.covers.length; i++) {
                const cover = overlayByTitle(c.covers[i]);
                if (cover && workspace.raiseWindow) workspace.raiseWindow(cover);
                setOverlayShown(c.covers[i], true);
            }
            if (c.with) for (let i = 0; i < c.with.length; i++) {
                const beside = find(c.with[i]);
                if (!beside) continue;
                if (beside.minimized) beside.minimized = false;
                if (workspace.raiseWindow) workspace.raiseWindow(beside);
            }
            if (w && w.minimized) w.minimized = false;
            if (w && (c.with || c.covers) && workspace.raiseWindow) workspace.raiseWindow(w);
            if (w) workspace.activeWindow = w;
            if (c.show) for (let i = 0; i < c.show.length; i++) setOverlayShown(c.show[i], true);
            if (c.q) send("Result", { q: c.q, ok: !!w && workspace.activeWindow === w });
            break;
        case "restoreBehind": {
            // Restored and put back under the client in front within one script call, so it never shows on top.
            // Whatever has focus by now (maybe another app) keeps it, and stays above both.
            const front = find(c.front);
            if (!w || !front || front.minimized) break;
            const active = workspace.activeWindow;
            const before = workspace.stackingOrder.slice();
            w.minimized = false;
            // Everything from the client in front upward goes back over it in the order it had: one stack's spot can lie
            // inside another's, and a cover or another app may be up there.
            if (workspace.raiseWindow)
                for (let i = before.indexOf(front); i >= 0 && i < before.length; i++)
                    if (before[i] !== w && !before[i].minimized) workspace.raiseWindow(before[i]);
            if (active && workspace.activeWindow !== active) workspace.activeWindow = active;
            break;
        }
        case "close":
            if (w) w.closeWindow();
            break;
        case "stacking":
            send("Result", { q: c.q, stack: stacking() });
            break;
        case "overlayShown":
            setOverlayShown(c.title, !!c.shown);
            break;
        case "overlay": {
            // One of LandMark's combat-alert overlays, found by its unique title. A new overlay may not be
            // here yet (LandMark hides and shows it once so KWin rereads its type), so the spot is kept and
            // applied when the window appears.
            overlays[c.title] = c.r;
            covers[c.title] = !!c.cover;
            const all = workspace.windowList();
            for (let i = 0; i < all.length; i++) {
                if (titleOf(all[i]) === c.title) {
                    placeOverlay(all[i]);
                    break;
                }
            }
            break;
        }
        case "state":
            send("Result", { q: c.q, state: state() });
            break;
    }
}

function poll() {
    callDBus(SERVICE, PATH, IFACE, "Next", function (json) {
        try {
            const list = JSON.parse(json);
            for (let i = 0; i < list.length; i++) {
                try { run(list[i]); }
                catch (e) { send("Log", "Command " + list[i].op + " failed: " + e); }
            }
        } catch (e) {
            send("Log", "Bad command list: " + e);
        }
        poll();
    });
}

const existing = workspace.windowList();
for (let i = 0; i < existing.length; i++) hook(existing[i]);
workspace.windowAdded.connect(function (w) {
    if (overlayShown[titleOf(w)] === false) w.opacity = 0;
    if (overlays[titleOf(w)]) placeOverlay(w);
    hook(w);
});
workspace.windowRemoved.connect(function (w) {
    const id = idOf(w);
    delete held[id];
    if (reported[id]) {
        delete reported[id];
        send("Gone", id);
    }
});
workspace.windowActivated.connect(function (w) { send("Active", pidOf(w)); });
workspace.screensChanged.connect(function () { send("Screens", screens()); });
send("Hello", state());
poll();
