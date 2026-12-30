function isAcer(w) {
    if (!w) return false;
    // Only the flyout's own toplevel. KWin also fires windowAdded / frameGeometryChanged for
    // transient windows (ComboBox dropdowns, menus, dialogs), and an xdg_popup inherits the
    // client's resourceClass ("AcerHelper"). Moving those to the corner is what dragged every
    // dropdown to the bottom-right of the screen; normalWindow also excludes dialogs.
    if (w.transient === true || w.normalWindow !== true) return false;
    var s = (w.resourceClass || "") + " " + (w.resourceName || "") + " " + (w.caption || "");
    return s.indexOf("AcerHelper") >= 0 || s.indexOf("Acer Nitro") >= 0;
}

function place(w) {
    if (!isAcer(w)) return;
    var area = workspace.clientArea(KWin.MaximizeArea, w);
    var g = w.frameGeometry;
    if (g.width <= 0 || g.height <= 0) return;
    var gap = 20;
    var x = area.x + area.width - g.width - gap;
    var y = area.y + area.height - g.height - gap;
    if (Math.abs(g.x - x) < 2 && Math.abs(g.y - y) < 2) return;
    w.frameGeometry = { x: x, y: y, width: g.width, height: g.height };
}

function attach(w) {
    place(w);
    if (w.frameGeometryChanged && w.frameGeometryChanged.connect)
        w.frameGeometryChanged.connect(function () { place(w); });
}

workspace.windowAdded.connect(attach);
workspace.windowActivated.connect(function (w) { place(w); });
workspace.windowList().forEach(attach);
