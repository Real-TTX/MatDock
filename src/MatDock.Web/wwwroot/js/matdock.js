/* MatDock front-end enhancements — vanilla JS, no dependencies. */
(function () {
    "use strict";

    /* ---------------- The user's time zone ----------------
       The server writes the times of a page (a container runs in UTC: a check at 00:31 stood there as 23:31). The browser names its zone in the
       cookie md-tz and the server uses it from the next page on (UserClock). <meta name="md-time-zone"> says which zone this page is in: when it
       is another one than the browser's, the page is read once more, unless it carries a message that would be lost or a form was just filled. */
    (function () {
        try {
            var zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
            var meta = document.querySelector('meta[name="md-time-zone"]');
            if (!zone || !meta || meta.content === zone) { return; }
            var wanted = "md-tz=" + encodeURIComponent(zone);
            var had = document.cookie.split("; ").indexOf(wanted) >= 0;
            document.cookie = wanted + "; path=/; max-age=31536000; samesite=lax";
            // Already named and the server did not take it (it does not know the zone): nothing more to do. A cookie that did not stick: neither.
            if (had || document.cookie.split("; ").indexOf(wanted) < 0) { return; }
            if (document.querySelector("[data-toast], .mat-alert, .input-validation-error") || window.sessionStorage.getItem("md-tz-read")) { return; }
            window.sessionStorage.setItem("md-tz-read", "1");
            window.location.reload();
        } catch (e) { /* no Intl or no storage: the server's zone stays */ }
    })();

    /* ---------------- The tabs of the settings ----------------
       On a phone the strip scrolls sideways: the current tab is brought into view. Only the strip moves, not the page. */
    document.querySelectorAll("nav.mat-tabs").forEach(function (strip) {
        var current = strip.querySelector('.mat-tab[aria-current="page"]');
        if (!current || strip.scrollWidth <= strip.clientWidth) { return; }
        var left = current.getBoundingClientRect().left - strip.getBoundingClientRect().left + strip.scrollLeft;
        strip.scrollLeft = Math.max(0, left - (strip.clientWidth - current.offsetWidth) / 2);
    });

    /* ---------------- The toolbar of a list (_Toolbar) ----------------
       A list the server searches is read again on Enter (its form) and when the field is emptied with its x. The dialogs send with Apply. What is empty
       or at its default stays out of the address. */
    document.querySelectorAll("form.md-list-form").forEach(function (form) {
        form.addEventListener("formdata", function (e) {
            Array.prototype.forEach.call(form.elements, function (el) {
                if (el.name && (e.formData.get(el.name) === "" || e.formData.get(el.name) === el.getAttribute("data-default"))) { e.formData.delete(el.name); }
            });
        });
        Array.prototype.forEach.call(form.elements, function (el) {
            if (el.type !== "search" || el.getAttribute("data-filter-input")) { return; }
            el.addEventListener("search", function () { if (!el.value && el.defaultValue) { form.requestSubmit(); } });
        });
    });

    /* ---------------- Search in the page ----------------
       <input type="search" data-filter-input="#list"> hides the rows of a list that is in the page completely: every element with data-search (the text
       that is searched; empty = what the row says). A group without a row left ([data-filter-group]) goes too, [data-filter-count] says how many there
       are, [data-filter-empty] that nothing matches. Applied again after a live refresh. The address and the links of the list ([data-list-link])
       carry the text, so a filter, a reload or the way back keeps it. */
    document.querySelectorAll("[data-filter-input^='#']").forEach(function (input) {
        var list = document.querySelector(input.getAttribute("data-filter-input"));
        if (!list) { return; }
        var scope = list.closest(".mat-list") || document;
        var words;

        function fits(row) {
            var text = (row.getAttribute("data-search") || row.textContent).toLowerCase();
            return words.every(function (w) { return text.indexOf(w) >= 0; });
        }

        function apply() {
            words = input.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
            var rows = Array.prototype.slice.call(list.querySelectorAll("[data-search]"));
            var shown = rows.filter(function (row) { row.hidden = !fits(row); return !row.hidden; }).length;
            list.querySelectorAll("[data-filter-group]").forEach(function (group) { group.hidden = !group.querySelector("[data-search]:not([hidden])"); });
            var empty = list.querySelector("[data-filter-empty]");
            if (empty) { empty.hidden = shown > 0; }
            var count = scope.querySelector("[data-filter-count]");
            if (count) {
                var total = parseInt(count.getAttribute("data-total"), 10);
                count.textContent = (shown === total ? "" : shown + " of ") + total + " " + count.getAttribute(total === 1 ? "data-one" : "data-many");
            }
            document.dispatchEvent(new CustomEvent("matdock:filtered"));
        }

        function carry(href) {
            var url = new URL(href, location.href);
            if (input.value.trim()) { url.searchParams.set(input.name, input.value.trim()); } else { url.searchParams.delete(input.name); }
            return url.href;
        }

        input.addEventListener("input", function () {
            apply();
            if (!input.name) { return; }
            history.replaceState(history.state, "", carry(location.href));
            scope.querySelectorAll("a[data-list-link]").forEach(function (a) { a.href = carry(a.href); });
        });
        // Enter: everything is filtered already. On a phone it puts the keyboard away.
        input.addEventListener("keydown", function (e) {
            if (e.key !== "Enter") { return; }
            e.preventDefault();
            if (window.matchMedia("(pointer: coarse)").matches) { input.blur(); }
        });
        list.addEventListener("click", function (e) {
            if (!e.target.closest("[data-filter-reset=search]")) { return; }
            e.preventDefault();
            input.value = "";
            input.dispatchEvent(new Event("input"));
            input.focus();
        });
        document.addEventListener("matdock:live", apply);
        if (input.value) { apply(); }
    });

    /* ---------------- A question that counts: "Delete 3 images?" (data-confirm-title-one / -many) ------- */
    function countTitle(el, n) {
        if (el.hasAttribute("data-confirm-title-many")) {
            el.setAttribute("data-confirm-title", el.getAttribute(n === 1 ? "data-confirm-title-one" : "data-confirm-title-many").replace("{n}", n));
        }
    }
    // The buttons of the bulk bar: set on the way down to the button, before the toolkit asks.
    window.addEventListener("click", function (e) {
        var button = e.target.closest && e.target.closest("[data-bulk-bar] [data-confirm-title-many]");
        if (button) { countTitle(button, Number(button.closest("[data-bulk-bar]").querySelector("[data-bulk-count]").textContent)); }
    }, true);

    /* ---------------- A form that says what it does with the ticked boxes: "Delete 2 networks", and nothing without one (data-count-ticked) ------- */
    document.querySelectorAll("form[data-count-ticked]").forEach(function (form) {
        var label = form.querySelector("[data-ticked]");
        function count() {
            var n = form.querySelectorAll("input[type=checkbox]:checked").length;
            label.textContent = label.getAttribute(n === 1 ? "data-one" : "data-many").replace("{n}", n);
            label.closest("button").disabled = n === 0;
            countTitle(form, n);
        }
        form.addEventListener("change", count);
        window.addEventListener("pageshow", count);
        count();
    });

    /* ---------------- A restore: the question names what is really replaced, and replacing the data of another place than the backup's own is ticked by hand ------- */
    document.querySelectorAll("form[data-restore-title]").forEach(function (form) {
        var name = form.elements["Input.Name"], env = form.elements["Input.EnvironmentId"];
        var replace = form.querySelector("input[type=checkbox][name='Input.Overwrite']");
        function own() { return name.value.trim() === form.getAttribute("data-own-name") && env.value === form.getAttribute("data-own-env"); }
        function ask() {
            var chosen = env.options[env.selectedIndex];
            var fill = function (text) { return text.replace("{name}", function () { return name.value.trim(); }).replace("{env}", function () { return chosen ? chosen.text : ""; }); };
            form.setAttribute("data-confirm-title", fill(form.getAttribute("data-restore-title")));
            form.setAttribute("data-confirm", fill(form.getAttribute(replace && !replace.checked ? "data-restore-keep" : "data-restore-replace")));
        }
        function moved() { if (replace && !own()) { replace.checked = false; } ask(); }
        name.addEventListener("input", moved);
        env.addEventListener("change", moved);
        form.addEventListener("change", ask);
        window.addEventListener("pageshow", ask);
        ask();
    });

    /* ---------------- Select that navigates to a URL on change (data-nav-select="…{v}…") ------- */
    document.querySelectorAll("[data-nav-select]").forEach(function (sel) {
        sel.addEventListener("change", function () {
            var tpl = sel.getAttribute("data-nav-select");
            window.location.href = tpl.replace("{v}", encodeURIComponent(sel.value));
        });
    });

    /* ---------------- Read-only fields that select their whole text on click ---------------- */
    document.querySelectorAll("[data-select-on-click]").forEach(function (el) {
        el.addEventListener("click", function () { el.select(); });
    });

    /* ---------------- "Test connection" of a form ----------------
       The fields are tried as they are and the answer stands below the buttons: nothing is submitted, so a typed password stays where it is. */
    document.addEventListener("click", function (e) {
        var button = e.target.closest("[data-test-form]");
        if (!button) { return; }
        var form = button.closest("form");
        var answer = form.querySelector("[data-test-answer]");
        var show = function (ok, message) {
            var alert = document.createElement("div");
            alert.className = "mat-alert " + (ok ? "mat-alert--success" : "mat-alert--danger");
            alert.innerHTML = '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-' + (ok ? "check-circle" : "x-circle") + '"></use></svg><div class="mat-alert__body mat-text-break"></div>';
            alert.lastElementChild.textContent = message;
            answer.replaceChildren(alert);
        };
        button.disabled = true;
        button.setAttribute("aria-busy", "true");
        answer.replaceChildren();
        fetch(button.getAttribute("data-test-form"), { method: "POST", body: new FormData(form), credentials: "same-origin" })
            .then(function (r) { return r.ok ? r.json() : Promise.reject(); })
            .then(function (r) { show(r.ok, r.message); })
            .catch(function () { show(false, "No answer from MatDock. Reload the page and try again."); })
            .finally(function () { button.disabled = false; button.removeAttribute("aria-busy"); });
    });

    /* ---------------- Names to tick (_NamePicker) ----------------
       The filter hides rows; "Select all" and "None" act on the rows it shows. Delegated: a schedule reads its list again for another environment. */
    document.addEventListener("input", function (e) {
        var filter = e.target.closest("[data-vol-filter]");
        if (!filter) { return; }
        var q = filter.value.trim().toLowerCase();
        filter.closest("[data-vol-picker]").querySelectorAll("[data-vol-row]").forEach(function (r) {
            r.hidden = q !== "" && r.getAttribute("data-name").toLowerCase().indexOf(q) === -1;
        });
    });
    document.addEventListener("click", function (e) {
        var set = e.target.closest("[data-vol-set]");
        if (!set) { return; }
        var picker = set.closest("[data-vol-picker]");
        picker.querySelectorAll("[data-vol-row]:not([hidden]) input").forEach(function (c) { c.checked = set.getAttribute("data-vol-set") === "all"; });
        picker.dispatchEvent(new Event("change", { bubbles: true }));
    });

    /* ---------------- Migrate page: what depends on the number of chosen volumes ---------------- */
    (function () {
        var picker = document.querySelector("[data-migrate-volumes]");
        if (!picker) { return; }
        function update() {
            var n = picker.querySelectorAll("[data-vol-row] input:checked").length;
            document.getElementById("mig-count").textContent = n;
            document.getElementById("mig-start").disabled = n === 0;
            document.getElementById("mig-rename").hidden = n !== 1;
            document.getElementById("mig-multi-note").hidden = n <= 1;
        }
        picker.addEventListener("change", update);
        update();
    })();

    /* ---------------- A schedule: its volumes and stacks are those of its environment ---------------- */
    (function () {
        var action = document.getElementById("Input_Action");
        var env = document.getElementById("Input_EnvironmentId");
        var lists = Array.prototype.slice.call(document.querySelectorAll("[data-names]"));
        if (!action || !env || !lists.length) { return; }

        function chosen(list) {
            return Array.prototype.slice.call(list.querySelectorAll("input[name]:checked, select")).map(function (i) { return i.value; }).filter(Boolean);
        }

        // Only the list of the chosen action, and only when it is not that of the environment: volumes are asked over SSH.
        function load() {
            lists.forEach(function (list) {
                if (list.closest("[hidden]") || list.getAttribute("data-env") === env.value) { return; }
                var asked = env.value;
                list.setAttribute("data-env", asked);
                list.setAttribute("aria-busy", "true");
                var query = new URLSearchParams({ handler: "Names", kind: list.getAttribute("data-names"), environmentId: asked });
                chosen(list).forEach(function (n) { query.append("names", n); });
                fetch("/Schedules/Edit?" + query, { credentials: "same-origin" })
                    .then(function (r) { return r.ok ? r.text() : Promise.reject(); })
                    .then(function (html) { if (list.getAttribute("data-env") === asked) { list.innerHTML = html; } })
                    .catch(function () { list.removeAttribute("data-env"); })
                    .finally(function () { list.removeAttribute("aria-busy"); });
            });
        }

        // A volume lives on one environment: "All environments" is no answer there.
        function sync() {
            var one = action.value === "Backup";
            env.required = one;
            env.options[0].textContent = one ? "Choose an environment" : "All environments";
            load();
        }

        action.addEventListener("change", function () { window.setTimeout(sync); }); // after the fields of the action are shown
        env.addEventListener("change", load);
        sync();
    })();

    /* ---------------- Lightweight code editor (YAML / .env) ----------------
       Overlay highlighter: a transparent <textarea> sits over a syntax-coloured <pre>,
       scroll-synced. No dependencies/CDN; activated on <textarea data-code="yaml|env">. */
    (function () {
        function esc(s) {
            return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
        }

        function hlYaml(src) {
            return esc(src).replace(
                /(^[ \t]*#.*$)|("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')|(\$\{[^}]*\}|\$[A-Za-z_][A-Za-z0-9_]*)|(^[ \t]*(?:- )?)([A-Za-z0-9_.\-]+)(:)(?=\s|$)|(#.*$)/gm,
                function (m, cfull, str, varr, kpre, key, colon, cinl) {
                    if (cfull !== undefined) { return '<span class="mat-code__com">' + cfull + '</span>'; }
                    if (str !== undefined) { return '<span class="mat-code__str">' + str + '</span>'; }
                    if (varr !== undefined) { return '<span class="mat-code__attr">' + varr + '</span>'; }
                    if (key !== undefined) { return kpre + '<span class="mat-code__kw">' + key + '</span>' + colon; }
                    if (cinl !== undefined) { return '<span class="mat-code__com">' + cinl + '</span>'; }
                    return m;
                });
        }

        function hlEnv(src) {
            return esc(src).replace(
                /(^[ \t]*#.*$)|(\$\{[^}]*\}|\$[A-Za-z_][A-Za-z0-9_]*)|(^[ \t]*(?:export[ \t]+)?)([A-Za-z_][A-Za-z0-9_]*)(=)/gm,
                function (m, com, varr, kpre, key, eq) {
                    if (com !== undefined) { return '<span class="mat-code__com">' + com + '</span>'; }
                    if (varr !== undefined) { return '<span class="mat-code__attr">' + varr + '</span>'; }
                    if (key !== undefined) { return kpre + '<span class="mat-code__kw">' + key + '</span>' + eq; }
                    return m;
                });
        }

        document.querySelectorAll("textarea[data-code]").forEach(function (ta) {
            var hl = ta.getAttribute("data-code") === "env" ? hlEnv : hlYaml;

            var wrap = document.createElement("div");
            wrap.className = "md-code";
            var pre = document.createElement("pre");
            pre.className = "md-code__hl";
            pre.setAttribute("aria-hidden", "true");
            var code = document.createElement("code");
            pre.appendChild(code);

            ta.parentNode.insertBefore(wrap, ta);
            wrap.appendChild(pre);
            wrap.appendChild(ta);

            // The coloured copy covers only the textarea's client box: a scrollbar that takes room (macOS with a mouse or
            // "always show scroll bars", Windows) makes that box smaller, and without this the copy scrolled less far than the
            // text, so at the end of a long file the caret stood a line above the text one sees.
            function fit() {
                pre.style.right = (ta.offsetWidth - ta.clientWidth) + "px";
                pre.style.bottom = (ta.offsetHeight - ta.clientHeight) + "px";
            }
            function render() { code.innerHTML = hl(ta.value) + "\n"; fit(); }
            function sync() { pre.scrollTop = ta.scrollTop; pre.scrollLeft = ta.scrollLeft; }

            ta.addEventListener("input", function () { render(); sync(); });
            ta.addEventListener("scroll", sync);
            if (window.ResizeObserver) { new ResizeObserver(function () { fit(); sync(); }).observe(ta); }
            // Tab inserts two spaces instead of moving focus (indentation-friendly).
            ta.addEventListener("keydown", function (e) {
                if (e.key === "Tab" && !e.shiftKey) {
                    e.preventDefault();
                    var s = ta.selectionStart, en = ta.selectionEnd;
                    ta.value = ta.value.slice(0, s) + "  " + ta.value.slice(en);
                    ta.selectionStart = ta.selectionEnd = s + 2;
                    render(); sync();
                }
            });
            render();
            sync();
        });
    })();

    /* ---------------- Selection of a filtered list ----------------
       "Select all" leaves the rows the filter hid alone (MatUi 0.9.3); a row that was ticked before the filter hid it loses
       its tick here, so a bulk action never reaches what the user does not see. */
    (function () {
        document.addEventListener("matdock:filtered", function () {
            document.querySelectorAll("[data-selectable]").forEach(function (box) {
                var first = box.querySelector("input[data-select-row]");
                box.querySelectorAll("input[data-select-row]:checked").forEach(function (check) {
                    var row = check.closest("[data-search], tr, .mat-tile");
                    if (row && row.hidden) { check.checked = false; }
                });
                // MatUi counts again on a change of a row: the bar, and the select-all box for the rows that are shown now.
                if (first) { first.dispatchEvent(new Event("change", { bubbles: true })); }
            });
        });
    })();

    /* ---------------- Live regions ----------------
       <div id="…" data-live="20"> is read again every 20 s (at least 10) while the tab is visible: the page is fetched
       once more and the region's content replaced by the new one. Skipped while something inside has the focus, a row
       of it is ticked or a POST is running, so nothing changes under the user's hand. Fires "matdock:live" on document afterwards. */
    (function () {
        // An empty data-live (a run that has ended) is not read.
        var regions = Array.prototype.slice.call(document.querySelectorAll("[data-live][id]")).filter(function (r) { return !!r.getAttribute("data-live"); });
        if (regions.length === 0 || !window.fetch || !window.DOMParser) { return; }
        var seconds = Math.max(2, parseInt(regions[0].getAttribute("data-live"), 10) || 20);
        var busy = false;
        // The user is at it: the focus is inside, or a row is ticked. Asked before reading the page and again when it arrives (reading a page of
        // many containers takes seconds; a tick made meanwhile must not be wiped by the old answer).
        function held() {
            var focused = document.activeElement;
            if (focused && focused !== document.body && regions.some(function (r) { return r.contains(focused); })) { return true; }
            return regions.some(function (r) { return r.querySelector("input[data-select-row]:checked"); });
        }
        function ids(region, selector, attribute) {
            return Array.prototype.map.call(region.querySelectorAll(selector), function (el) { return el.getAttribute(attribute); });
        }
        function refresh() {
            if (regions.length === 0 || busy || document.hidden || document.querySelector(".is-loading") || held()) { return; }
            busy = true;
            fetch(location.href, { credentials: "same-origin", headers: { "X-Requested-With": "matdock-live" } })
                .then(function (r) { return r.ok && !r.redirected ? r.text() : null; })
                .then(function (html) {
                    if (!html || held()) { return; }
                    var doc = new DOMParser().parseFromString(html, "text/html");
                    var reload = false;
                    regions.forEach(function (region) {
                        var fresh = doc.getElementById(region.id);
                        if (fresh) {
                            // What the user opened stays open: the containers of a stack, as a row of the list or as a card.
                            var rows = ids(region, '[data-toggle-row][aria-expanded="true"]', "aria-controls");
                            var cards = {};
                            region.querySelectorAll("details[data-keep-open]").forEach(function (d) { cards[d.id] = d.open; });
                            region.innerHTML = fresh.innerHTML;
                            if (window.MatUi) { window.MatUi.refresh(region); }
                            region.querySelectorAll("[data-toggle-row]").forEach(function (b) { if (rows.indexOf(b.getAttribute("aria-controls")) >= 0) { matdockToggleRow(b); } });
                            region.querySelectorAll("details[data-keep-open]").forEach(function (d) { if (d.id in cards) { d.open = cards[d.id]; } });
                            // Done (a run that ended): the region is no longer read; data-live-done="reload" reads the whole page once instead.
                            if (!fresh.getAttribute("data-live")) {
                                region.removeAttribute("data-live");
                                reload = reload || region.getAttribute("data-live-done") === "reload";
                            }
                        }
                    });
                    regions = regions.filter(function (r) { return !!r.getAttribute("data-live"); });
                    if (reload) { location.reload(); return; }
                    if (regions.length === 0) { clearInterval(timer); }
                    document.dispatchEvent(new CustomEvent("matdock:live"));
                })
                .catch(function () { /* next round */ })
                .then(function () { busy = false; });
        }
        var timer = setInterval(refresh, seconds * 1000);
        document.addEventListener("visibilitychange", function () { if (!document.hidden) { refresh(); } });
        // Back online: read the page again at once, so nothing stale stays on screen.
        window.addEventListener("online", refresh);
    })();

    /* ---------------- Connection lost ----------------
       While the browser is offline a notice stands at the top of the content: what is on the page may be old and nothing can be
       saved. When the connection is back the notice goes, a short toast says so, and the live regions read their page again
       (see above). The service worker shows /offline.html only when a page is opened without a connection. */
    (function () {
        var notice = null;

        function show() {
            var main = document.getElementById("main");
            if (notice || !main) { return; }
            notice = document.createElement("div");
            notice.className = "mat-alert mat-alert--warning md-offline";
            notice.setAttribute("role", "status");
            notice.innerHTML = '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-alert"></use></svg><div class="mat-alert__body"></div>';
            notice.querySelector(".mat-alert__body").textContent = "You're offline. What you see may be out of date, and nothing can be saved until the connection is back.";
            main.insertBefore(notice, main.firstChild);
        }

        function hide() {
            if (!notice) { return; }
            notice.remove();
            notice = null;
            if (window.MatUi && window.MatUi.toast) { window.MatUi.toast("Back online.", { tone: "success", timeout: 3000 }); }
        }

        window.addEventListener("offline", show);
        window.addEventListener("online", hide);
        if (navigator.onLine === false) { show(); }
    })();

    /* ---------------- MatDock restarts itself ----------------
       A deploy, an update or a restart of MatDock's own stack or container ends with "MatDock restarts itself now" (a helper container
       does it a few seconds later). Then a notice stands at the top of the content, /api/health is asked until MatDock was away and
       answers again, and the page loads anew (without ?op=, whose output the restart did not keep). The console calls it too. */
    var RESTART_MARKER = "MatDock restarts itself now";
    window.MatDockRestart = (function () {
        var waiting = false;

        function wait(onBack) {
            if (waiting) { return; }
            waiting = true;
            var main = document.getElementById("main");
            var notice = document.createElement("div");
            notice.className = "mat-alert mat-alert--info md-offline";
            notice.setAttribute("role", "status");
            notice.innerHTML = '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-refresh"></use></svg><div class="mat-alert__body"></div>';
            notice.querySelector(".mat-alert__body").textContent = "MatDock restarts itself if anything changed. This page loads again once it is back.";
            if (main) { main.insertBefore(notice, main.firstChild); }

            var wasAway = false, started = Date.now();
            function back() {
                if (onBack) { onBack(); return; }
                var u = new URL(window.location.href);
                u.searchParams.delete("op");
                window.location.href = u.toString();
            }
            function ask() {
                fetch("/api/health", { cache: "no-store", credentials: "same-origin" })
                    .then(function (r) {
                        if (r.ok && wasAway) { back(); return; }
                        if (!r.ok) { wasAway = true; }
                        // When compose changed nothing MatDock is not restarted; it may also have been away between two questions.
                        // Either way the page loads anyway after 25 seconds.
                        if (Date.now() - started > 25000) { back(); return; }
                        window.setTimeout(ask, 1500);
                    })
                    .catch(function () { wasAway = true; window.setTimeout(ask, 1500); });
            }
            window.setTimeout(ask, 1500);
        }

        return { marker: RESTART_MARKER, wait: wait };
    })();
    document.querySelectorAll("[data-toast], .mat-alert__body").forEach(function (el) {
        var text = el.getAttribute("data-toast") || el.textContent || "";
        if (text.indexOf(RESTART_MARKER) >= 0) { window.MatDockRestart.wait(); }
    });

    /* ---------------- Network map: hovering a network or a container lights its lines ---------------- */
    document.querySelectorAll(".md-netmap__svg").forEach(function (svg) {
        function light(node, on) {
            var net = node.getAttribute("data-net"), con = node.getAttribute("data-con");
            svg.querySelectorAll(".md-netmap__edge").forEach(function (edge) {
                var hit = (net && edge.getAttribute("data-net") === net) || (con && edge.getAttribute("data-con") === con);
                edge.classList.toggle("is-lit", on && !!hit);
            });
        }
        svg.querySelectorAll(".md-netmap__node").forEach(function (node) {
            node.addEventListener("mouseenter", function () { light(node, true); });
            node.addEventListener("mouseleave", function () { light(node, false); });
            node.addEventListener("focusin", function () { light(node, true); });
            node.addEventListener("focusout", function () { light(node, false); });
        });
    });

    /* ---------------- Unsaved changes ----------------
       <form data-guard>: leaving the page asks first while the form is not as it was; sending the form does not. data-guard="dirty": the page came back
       with what was typed and not saved, so it asks from the start. The start is taken once the toolkit has filled its own fields in (load). */
    document.querySelectorAll("form[data-guard]").forEach(function (form) {
        var start = null, sent = false;
        function state() {
            var fields = [];
            new FormData(form).forEach(function (value, name) {
                if (name !== "__RequestVerificationToken") { fields.push([name, typeof value === "string" ? value : value.name]); }
            });
            return JSON.stringify(fields);
        }
        window.addEventListener("load", function () { start = state(); });
        document.addEventListener("submit", function (e) { if (e.target === form && !e.defaultPrevented) { sent = true; } });
        window.addEventListener("pageshow", function (e) { if (e.persisted) { sent = false; } });
        window.addEventListener("beforeunload", function (e) {
            if (sent || start === null || (form.getAttribute("data-guard") !== "dirty" && state() === start)) { return; }
            e.preventDefault();
            e.returnValue = ""; // older browsers ask only with this
        });
    });

    /* ---------------- A POST that takes a while (prune, migrate, backup, deploy) ----------------
       The button that sent the form turns into a spinner (MatUi .is-loading). Registered after the toolkit's confirm, so a
       declined question (defaultPrevented) shows nothing. Visual only: no disabled, which would drop the button's name/value. */
    document.addEventListener("submit", function (e) {
        if (e.defaultPrevented) { return; }
        var form = e.target;
        if (!(form instanceof HTMLFormElement)) { return; }
        if ((form.method || "get").toLowerCase() !== "post") { return; }
        // An action of a list comes back to the list as it is now: its search, filters, sort and page (ListReturnFilter). A field of the form may be
        // called "action", so the address is read from the attribute.
        if (location.search && document.querySelector("form.md-list-form")) {
            var action = new URL(form.getAttribute("action") || location.href, location.href);
            if (action.pathname === location.pathname) {
                action.searchParams.set("list", location.search);
                form.setAttribute("action", action.href);
            }
        }
        var btn = e.submitter || form.querySelector('button[type="submit"], button:not([type])');
        if (btn) { btn.classList.add("is-loading"); }
    });

    // A back/forward cache restore can show the page mid-request again.
    window.addEventListener("pageshow", function () {
        document.querySelectorAll(".is-loading").forEach(function (b) { b.classList.remove("is-loading"); });
    });
})();

/* A button with data-prompt asks for a value (data-prompt-title and data-prompt-ok name the dialog, data-prompt-value is the default) and sends its
   form with it in the field [data-prompt-target]; a submit button takes its own name and value along, so the rows of a list share one form. The texts
   come from attributes, never from script source, so a file name is only text. */
document.addEventListener("click", function (e) {
    var btn = e.target.closest ? e.target.closest("button[data-prompt]") : null;
    if (btn) { e.preventDefault(); matdockPromptSubmit(btn); return; }
    var toggle = e.target.closest ? e.target.closest("[data-toggle-row]") : null;
    if (toggle) { matdockToggleRow(toggle); }
});

/* The environment switch in the menu: a menu item [data-env-set="id"] (0 = all). */
document.addEventListener("click", function (e) {
    var item = e.target.closest ? e.target.closest("[data-env-set]") : null;
    if (item) { matdockSetEnv(item.getAttribute("data-env-set")); }
});

/* A file field with data-submit-on-pick sends its form as soon as files are chosen; its label is the button and shows that it runs. */
document.addEventListener("change", function (e) {
    var input = e.target;
    if (!input.matches || !input.matches("input[type=file][data-submit-on-pick]") || !input.files.length) { return; }
    input.closest("label").classList.add("is-loading");
    input.form.requestSubmit();
});

function matdockPromptSubmit(btn) {
    var form = btn.form;
    if (!form) { return; }
    // The toolkit's dialog (MatUi.prompt) resolves with the text, or null when cancelled.
    window.MatUi.prompt(btn.getAttribute("data-prompt"), {
        title: btn.getAttribute("data-prompt-title") || undefined, ok: btn.getAttribute("data-prompt-ok") || undefined, value: btn.getAttribute("data-prompt-value") || ""
    }).then(function (value) {
        if (value === null || value === undefined) { return; }
        value = String(value).trim();
        if (value.length === 0) { return; }
        var input = form.querySelector("[data-prompt-target]");
        if (input) { input.value = value; }
        form.requestSubmit(btn.type === "submit" ? btn : undefined);
    });
}

/* Expandable table rows (Stacks list): toggle the detail row that immediately follows the
   clicked row and turn the chevron. The detail row is a sibling <tr class="md-stack-detail">. */
function matdockToggleRow(btn) {
    var row = btn.closest("tr");
    if (!row) { return; }
    var detail = row.nextElementSibling;
    if (!detail || !detail.classList.contains("md-stack-detail")) { return; }
    var wasHidden = detail.hasAttribute("hidden");
    if (wasHidden) { detail.removeAttribute("hidden"); } else { detail.setAttribute("hidden", ""); }
    btn.setAttribute("aria-expanded", wasHidden ? "true" : "false");
}

/* Global environment selector (sidebar): persist the choice in a cookie and open the list of the area the user is in
   (the active item of the menu). A detail page belongs to one environment, so its own address is not kept. */
function matdockSetEnv(value) {
    var v = value === "0" ? "all" : encodeURIComponent(value);
    document.cookie = "matdock.env=" + v + ";path=/;max-age=31536000;samesite=lax";
    var area = document.querySelector(".mat-nav__item.is-active");
    location.href = area ? area.getAttribute("href") : "/";
}
