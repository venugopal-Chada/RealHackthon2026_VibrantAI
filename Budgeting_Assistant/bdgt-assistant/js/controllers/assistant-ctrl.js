(function (angular) {
    "use strict";

    // Controller for the floating Budgeting Assistant widget. Holds the display
    // transcript (page.messages) and the opaque server conversation (page.convo)
    // that is round-tripped each turn. Handles the write-action confirmation flow.
    function BdgtAssistantCtrl($scope, bdgtAssistantSvc, bdgtMarkdown, bdgtAssistantCapture) {
        var page = this;

        page.open = false;
        page.busy = false;
        page.input = "";
        page.messages = [];     // [{ role, text, html?, image? }]
        page.convo = null;      // server-side Anthropic-format conversation
        page.pending = null;    // { toolUseId, toolName, summary } when awaiting confirmation
        page.attachment = null; // { mediaType, dataUrl, data } pending screenshot to send
        page.capturing = false; // capture in progress
        page.captureError = null;
        page.crop = null;       // crop overlay state (see startCapture)
        page.size = { w: 460, h: 580 }; // resizable panel size (px)
        page.resizing = false;
        page.regionSelecting = false;   // in-page region picker active
        page.region = null;

        // ---- helpers (declared before use to satisfy JSHint latedef) ----

        // Assistant replies are Markdown -> render to HTML; other roles stay plain.
        function pushAssistant(text) {
            page.messages.push({ role: "assistant", text: text, html: bdgtMarkdown.render(text) });
        }

        function scrollSoon() {
            $scope.$applyAsync(function () {
                var el = document.querySelector(".rp-bgt-assistant .rpa-messages");
                if (el) { el.scrollTop = el.scrollHeight; }
            });
        }

        function clamp(v, lo, hi) { return Math.max(lo, Math.min(hi, v)); }

        // Open the crop overlay for a captured canvas, sized to a fixed display width.
        function openCrop(canvas) {
            var dispW = 320;
            var scale = Math.min(1, dispW / canvas.width);
            page.crop = {
                canvas: canvas,
                previewUrl: canvas.toDataURL("image/jpeg", 0.6),
                scale: scale,
                dispW: Math.round(canvas.width * scale),
                dispH: Math.round(canvas.height * scale),
                rect: null,
                dragging: false,
                ox: 0,
                oy: 0
            };
        }

        // The server wraps the payload in ApiResponse<AssistantResponse>. Property
        // casing depends on the JSON formatter, so read both Pascal and camel case.
        function pick(o, pascal, camel) {
            if (!o) { return undefined; }
            return o[pascal] !== undefined ? o[pascal] : o[camel];
        }

        function onResponse(res) {
            page.busy = false;
            var data = (res && res.data) || {};
            var rec = pick(data, "Records", "records");
            if (rec === undefined) { rec = data; } // tolerate unwrapped responses
            rec = rec || {};

            var convo = pick(rec, "Messages", "messages");
            if (convo) { page.convo = convo; }

            var text = pick(rec, "AssistantText", "assistantText");
            if (text) { pushAssistant(text); }

            var pend = pick(rec, "Pending", "pending");
            page.pending = pend ? {
                toolUseId: pick(pend, "ToolUseId", "toolUseId"),
                toolName: pick(pend, "ToolName", "toolName"),
                summary: pick(pend, "Summary", "summary")
            } : null;

            scrollSoon();
        }

        function onError(res) {
            page.busy = false;
            var msg = "Sorry — something went wrong. Please try again.";
            if (res && res.data) {
                msg = pick(res.data, "MessageText", "messageText") || res.data.Message || msg;
            }
            pushAssistant(msg);
            scrollSoon();
        }

        // ---- view model ----

        page.toggle = function () {
            page.open = !page.open;
            if (page.open && page.messages.length === 0) {
                pushAssistant("Hi — I'm your Budgeting assistant. Ask about your budgets and reports, how to do something, or to run an action.");
            }
            if (page.open) { scrollSoon(); }
        };

        page.onKey = function (ev) {
            if (ev.keyCode === 13 && !ev.shiftKey) {
                ev.preventDefault();
                page.send();
            }
        };

        page.send = function () {
            var text = (page.input || "").trim();
            var att = page.attachment;
            if ((!text && !att) || page.busy) { return; }

            page.messages.push({ role: "user", text: text, image: att ? att.dataUrl : null });
            page.input = "";
            page.busy = true;
            scrollSoon();

            var payload = {
                message: text,
                messages: page.convo,
                pageContext: bdgtAssistantCapture.pageContext()
            };
            if (att) { payload.image = { mediaType: att.mediaType, data: att.data }; }
            page.attachment = null;

            bdgtAssistantSvc.sendMessage(payload).then(onResponse, onError);
        };

        // ---- screenshot capture + crop ----

        page.removeAttachment = function () { page.attachment = null; };

        page.startCapture = function (method) {
            if (page.capturing || page.crop) { return; }
            page.captureError = null;
            page.capturing = true;
            var p = method === "app" ? bdgtAssistantCapture.captureApp() : bdgtAssistantCapture.captureScreen();
            p.then(function (canvas) {
                $scope.$applyAsync(function () { openCrop(canvas); page.capturing = false; });
            }, function (err) {
                $scope.$applyAsync(function () {
                    page.captureError = (err && err.message) || "Capture failed.";
                    page.capturing = false;
                });
            });
        };

        page.cropDown = function (ev) {
            if (!page.crop) { return; }
            var r = ev.currentTarget.getBoundingClientRect();
            page.crop.dragging = true;
            page.crop.ox = clamp(ev.clientX - r.left, 0, page.crop.dispW);
            page.crop.oy = clamp(ev.clientY - r.top, 0, page.crop.dispH);
            page.crop.rect = { x: page.crop.ox, y: page.crop.oy, w: 0, h: 0 };
        };

        page.cropMove = function (ev) {
            if (!page.crop || !page.crop.dragging) { return; }
            var r = ev.currentTarget.getBoundingClientRect();
            var cx = clamp(ev.clientX - r.left, 0, page.crop.dispW);
            var cy = clamp(ev.clientY - r.top, 0, page.crop.dispH);
            page.crop.rect = {
                x: Math.min(cx, page.crop.ox), y: Math.min(cy, page.crop.oy),
                w: Math.abs(cx - page.crop.ox), h: Math.abs(cy - page.crop.oy)
            };
        };

        page.cropUp = function () { if (page.crop) { page.crop.dragging = false; } };

        // useSelection=true crops to the drawn rectangle; false uses the full image.
        page.confirmCrop = function (useSelection) {
            var c = page.crop;
            if (!c) { return; }
            var rect = null;
            if (useSelection && c.rect && c.rect.w > 4 && c.rect.h > 4) {
                rect = { x: c.rect.x / c.scale, y: c.rect.y / c.scale, w: c.rect.w / c.scale, h: c.rect.h / c.scale };
            }
            page.attachment = bdgtAssistantCapture.encode(c.canvas, rect);
            page.crop = null;
        };

        page.cancelCrop = function () { page.crop = null; };

        // ---- resize (drag the top-left grip; panel is anchored bottom-right) ----

        page.resizeStart = function (ev) {
            ev.preventDefault();
            page.resizing = true;
            page.rs = { x: ev.clientX, y: ev.clientY, w: page.size.w, h: page.size.h };
        };

        page.resizeMove = function (ev) {
            if (!page.resizing || !page.rs) { return; }
            page.size.w = clamp(page.rs.w + (page.rs.x - ev.clientX), 320, 960);
            page.size.h = clamp(page.rs.h + (page.rs.y - ev.clientY), 360, 900);
        };

        page.resizeEnd = function () { page.resizing = false; };

        // ---- in-page region select (the "+" button) ----

        page.startRegion = function () {
            if (page.busy || page.capturing) { return; }
            page.captureError = null;
            page.region = { rect: null, dragging: false, ox: 0, oy: 0 };
            page.regionSelecting = true;
        };

        page.cancelRegion = function () { page.regionSelecting = false; page.region = null; };

        page.regionDown = function (ev) {
            if (!page.region) { return; }
            page.region.dragging = true;
            page.region.ox = ev.clientX;
            page.region.oy = ev.clientY;
            page.region.rect = { x: ev.clientX, y: ev.clientY, w: 0, h: 0 };
        };

        page.regionMove = function (ev) {
            if (!page.region || !page.region.dragging) { return; }
            page.region.rect = {
                x: Math.min(ev.clientX, page.region.ox), y: Math.min(ev.clientY, page.region.oy),
                w: Math.abs(ev.clientX - page.region.ox), h: Math.abs(ev.clientY - page.region.oy)
            };
        };

        page.regionUp = function () {
            if (!page.region) { return; }
            page.region.dragging = false;
            var r = page.region.rect;
            if (!r || r.w < 6 || r.h < 6) { return; } // ignore a click / tiny drag
            var clientRect = { x: r.x, y: r.y, w: r.w, h: r.h };
            page.regionSelecting = false;
            page.region = null;
            page.capturing = true;
            bdgtAssistantCapture.captureRegion(clientRect).then(function (res) {
                $scope.$applyAsync(function () {
                    page.attachment = bdgtAssistantCapture.encode(res.canvas, res.crop);
                    page.capturing = false;
                });
            }, function (err) {
                $scope.$applyAsync(function () {
                    page.captureError = (err && err.message) || "Region capture failed.";
                    page.capturing = false;
                });
            });
        };

        // approved = true -> run the pending write; false -> cancel it.
        page.respond = function (approved) {
            if (!page.pending || page.busy) { return; }
            var p = page.pending;
            page.pending = null;
            page.messages.push({ role: "system", text: approved ? ("Running: " + p.summary) : "Action cancelled." });
            page.busy = true;
            scrollSoon();
            bdgtAssistantSvc
                .sendMessage({ messages: page.convo, confirm: { toolUseId: p.toolUseId, approved: approved } })
                .then(onResponse, onError);
        };
    }

    angular
        .module("budgeting")
        .controller("BdgtAssistantCtrl", ["$scope", "bdgtAssistantSvc", "bdgtMarkdown", "bdgtAssistantCapture", BdgtAssistantCtrl]);
})(angular);
