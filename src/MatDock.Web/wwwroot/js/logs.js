/* MatDock live log viewer: streams `docker logs -f` over a WebSocket, with search, pause, wrap, times and download.
   Every line comes with its time, so a stream that comes back goes on after the last line it showed. */
(function () {
    "use strict";

    var root = document.getElementById("logview");
    if (!root) { return; }

    var MAX_LINES = 5000;
    var AT_END = 40;                  // px from the end that still count as "at the end"
    var RETRY = [1, 2, 5, 10];        // seconds until the next try
    var AT_ONCE = 2000;               // ms: a stream that is over sooner is one of a container that does not run
    var QUIET = 8000;                 // ms: a stream that brings nothing for this long has no lines
    var STEADY = 5000;                // ms: a stream that holds this long after a break is back
    // "web-1  | 2026-12-25T22:35:01.123456789Z text": the service (stacks only), the time of Docker, the line.
    var LINE = /^([\w.-]+\s*\| ?)?(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)) ?/;

    var $ = function (sel) { return root.querySelector(sel); };
    var linesEl = $("[data-log-lines]");
    var paneEl = $("[data-log-pane]");
    var emptyEl = $("[data-log-empty]");
    var newestBtn = $("[data-log-newest]");
    var liveBtn = $("[data-log-live]");
    var liveLabel = $("[data-log-live-label]");
    var searchInput = $("[data-log-search]");
    var onlyBox = $("[data-log-only]");
    var foundEl = $("[data-log-found]");
    var matchesEl = $("[data-log-matches]");
    var tailSelect = $("[data-log-tail]");
    var timesItem = $("[data-log-timestamps]");
    var wrapItem = $("[data-log-wrap]");

    var state = {
        ws: null, timer: 0, tries: 0, follow: true, search: "",
        lines: [], pending: "", decoder: null,
        last: "", seen: {},           // the time of the newest line, over all and per service
        matches: [], matchIdx: -1
    };

    /* ---------- lines ---------- */
    function esc(s) { return s.replace(/[&<>]/g, function (c) { return { "&": "&amp;", "<": "&lt;", ">": "&gt;" }[c]; }); }

    function highlight(raw, term) {
        var out = "", low = raw.toLowerCase(), t = term.toLowerCase(), i = 0, j;
        while ((j = low.indexOf(t, i)) >= 0) {
            out += esc(raw.slice(i, j)) + "<mark>" + esc(raw.slice(j, j + t.length)) + "</mark>";
            i = j + t.length;
        }
        return out + esc(raw.slice(i));
    }

    function on(item) { return item.getAttribute("aria-checked") === "true"; }
    function textOf(line) { return line.service + (on(timesItem) && line.time ? line.time + " " : "") + line.text; }

    function renderLine(line) {
        var raw = textOf(line);
        var hit = !state.search || raw.toLowerCase().indexOf(state.search.toLowerCase()) >= 0;
        line.el.hidden = onlyBox.checked && !hit;
        if (state.search && hit) { line.el.innerHTML = highlight(raw, state.search); }
        else { line.el.textContent = raw; }
    }

    function pushLine(raw) {
        var m = LINE.exec(raw);
        var line = { service: (m && m[1]) || "", time: m ? m[2] : "", text: m ? raw.slice(m[0].length) : raw, el: document.createElement("div") };
        if (line.time) {
            // A stream that goes on starts with lines that are here already.
            if (line.time <= (state.resumed[line.service] || "")) { return; }
            state.seen[line.service] = line.time;
            if (line.time > state.last) { state.last = line.time; }
        } else if (state.lines.length && state.lines[state.lines.length - 1].text === line.text) {
            return; // the same message of MatDock at every try
        }
        line.el.className = "md-log__line";
        renderLine(line);
        linesEl.appendChild(line.el);
        state.lines.push(line);
        if (state.lines.length > MAX_LINES) { state.lines.shift().el.remove(); }
    }

    function refresh() {
        state.lines.forEach(renderLine);
        rebuildMatches();
        emptyEl.hidden = state.lines.length > 0;
        if (state.follow) { toEnd(); }
    }

    function clearLines() {
        state.lines = [];
        linesEl.textContent = "";
        state.matchIdx = -1;
        follow(true);
        refresh();
    }

    /* ---------- search ---------- */
    function rebuildMatches() {
        state.matches = Array.prototype.slice.call(linesEl.querySelectorAll("mark"));
        foundEl.hidden = !state.search;
        state.matchIdx = Math.min(state.matchIdx, state.matches.length - 1);
        matchesEl.textContent = state.matchIdx >= 0 ? (state.matchIdx + 1) + "/" + state.matches.length
            : state.matches.length + (state.matches.length === 1 ? " match" : " matches");
    }

    function gotoMatch(delta) {
        if (!state.matches.length) { return; }
        state.matchIdx = state.matchIdx < 0 ? (delta > 0 ? 0 : state.matches.length - 1)
            : (state.matchIdx + delta + state.matches.length) % state.matches.length;
        state.matches.forEach(function (m) { m.classList.remove("is-current"); });
        var m = state.matches[state.matchIdx];
        m.classList.add("is-current");
        m.scrollIntoView({ block: "center" });
        matchesEl.textContent = (state.matchIdx + 1) + "/" + state.matches.length;
    }

    /* ---------- follow: whoever stands at the end stays at the end ---------- */
    function follow(yes) { state.follow = yes; newestBtn.hidden = yes; }
    function toEnd() { paneEl.scrollTop = paneEl.scrollHeight; }
    paneEl.addEventListener("scroll", function () { follow(paneEl.scrollHeight - paneEl.scrollTop - paneEl.clientHeight <= AT_END); });
    newestBtn.addEventListener("click", function () { follow(true); toEnd(); paneEl.focus({ preventScroll: true }); });
    window.addEventListener("resize", function () { if (state.follow) { toEnd(); } });

    /* ---------- the stream; its state stands in the one button ---------- */
    var HINT = { live: "Pause", paused: "Go on", retry: "Connect now", ended: "The container has stopped. Connect again" };
    function show(name, label) {
        state.name = name;
        liveLabel.textContent = label;
        liveBtn.title = HINT[name] || "";
        liveBtn.setAttribute("aria-pressed", String(name === "live" || name === "connect"));
        liveBtn.classList.toggle("is-live", name === "live");
    }

    function stop() {
        clearTimeout(state.timer);
        var ws = state.ws;
        state.ws = null; // its onclose is not ours any more
        if (ws) { try { ws.close(); } catch (e) { /* it is closed already */ } }
    }

    function connect() {
        stop();
        var url = (location.protocol === "https:" ? "wss:" : "ws:") + "//" + location.host + "/logs/ws?envId=" + encodeURIComponent(root.dataset.envid) +
            (root.dataset.container ? "&container=" + encodeURIComponent(root.dataset.container) : "&stack=" + encodeURIComponent(root.dataset.stack)) +
            "&timestamps=1" + (state.last ? "&tail=" + MAX_LINES + "&since=" + encodeURIComponent(state.last) : "&tail=" + tailSelect.value);
        state.resumed = Object.assign({}, state.seen);
        state.pending = "";
        state.decoder = new TextDecoder("utf-8");
        var opened = Date.now();
        var ws = new WebSocket(url);
        ws.binaryType = "arraybuffer";
        state.ws = ws;
        if (!state.lines.length) { waiting(); }
        ws.onopen = function () { if (ws === state.ws && !state.tries) { show("live", "Live"); } };
        ws.onmessage = function (e) {
            if (ws !== state.ws) { return; }
            handleData(new Uint8Array(e.data));
        };
        ws.onclose = function (e) {
            if (ws !== state.ws) { return; }
            // A container that has just stopped may be restarting, so it gets its tries first.
            if (e.reason === "ended" && (state.tries ? state.tries >= RETRY.length : Date.now() - opened < AT_ONCE)) {
                state.tries = 0;
                emptyEl.textContent = "No lines yet.";
                show("ended", "Ended");
                return;
            }
            show("retry", "Reconnecting…");
            state.timer = setTimeout(connect, RETRY[Math.min(state.tries, RETRY.length - 1)] * 1000);
            state.tries++;
        };
        // After a break the button says "Live" once the stream has held for a moment, or brought something.
        if (state.tries) { state.timer = setTimeout(alive, STEADY); }
    }

    /* Nothing is there yet: that it has no lines is said only after the stream was open for a while. */
    function waiting() {
        clearTimeout(state.quiet);
        emptyEl.textContent = "Loading…";
        state.quiet = setTimeout(function () { emptyEl.textContent = "No lines yet."; }, QUIET);
    }

    function alive() {
        if (!state.ws || state.ws.readyState !== WebSocket.OPEN) { return; }
        clearTimeout(state.timer);
        state.tries = 0;
        show("live", "Live");
    }

    function handleData(bytes) {
        state.pending += state.decoder.decode(bytes, { stream: true });
        var parts = state.pending.split("\n");
        state.pending = parts.pop();
        if (!parts.length) { return; }
        var before = state.last;
        parts.forEach(function (raw) { pushLine(raw.replace(/\r$/, "")); });
        emptyEl.hidden = state.lines.length > 0;
        if (state.last !== before && state.name === "retry") { alive(); }
        if (state.search) { rebuildMatches(); }
        if (state.follow) { toEnd(); }
    }

    liveBtn.addEventListener("click", function () {
        if (state.name === "live" || state.name === "connect") { stop(); show("paused", "Paused"); return; }
        state.tries = 0;
        show("connect", "Connecting…");
        connect();
    });

    /* ---------- tools ---------- */
    tailSelect.addEventListener("change", function () {
        state.last = ""; state.seen = {}; state.tries = 0;
        clearLines();
        show("connect", "Connecting…");
        connect();
    });

    var searchTimer;
    searchInput.addEventListener("input", function () {
        clearTimeout(searchTimer);
        searchTimer = setTimeout(function () { state.search = searchInput.value.trim(); state.matchIdx = -1; refresh(); }, 150);
    });
    searchInput.addEventListener("keydown", function (e) {
        if (e.key === "Enter") { e.preventDefault(); gotoMatch(e.shiftKey ? -1 : 1); }
    });
    onlyBox.addEventListener("change", refresh);
    $("[data-log-next]").addEventListener("click", function () { gotoMatch(1); });
    $("[data-log-prev]").addEventListener("click", function () { gotoMatch(-1); });

    function wrap(yes) { wrapItem.setAttribute("aria-checked", String(yes)); paneEl.classList.toggle("is-wrap", yes); }
    wrapItem.addEventListener("click", function () { wrap(!on(wrapItem)); if (state.follow) { toEnd(); } });
    timesItem.addEventListener("click", function () { timesItem.setAttribute("aria-checked", String(!on(timesItem))); refresh(); });
    $("[data-log-clear]").addEventListener("click", clearLines);

    $("[data-log-download]").addEventListener("click", function () {
        var a = document.createElement("a");
        a.href = URL.createObjectURL(new Blob([state.lines.map(textOf).join("\n") + "\n"], { type: "text/plain" }));
        a.download = root.dataset.name + ".log";
        document.body.appendChild(a); a.click(); a.remove();
        setTimeout(function () { URL.revokeObjectURL(a.href); }, 1000);
    });

    window.addEventListener("pagehide", stop);
    window.addEventListener("pageshow", function (e) { if (e.persisted && state.name !== "paused") { connect(); } });

    /* ---------- start ---------- */
    wrap(window.matchMedia("(max-width: 720px)").matches); // sideways scrolling is no way to read on a phone
    show("connect", "Connecting…");
    connect();
})();
