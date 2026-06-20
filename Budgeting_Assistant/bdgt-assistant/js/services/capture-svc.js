(function (angular) {
    "use strict";

    // Screen/page capture helpers for the assistant widget.
    //   captureScreen() - browser-native getDisplayMedia (any screen/window/tab)
    //   captureApp()    - DOM snapshot of the app via html2canvas (lazy-loaded)
    //   encode()        - downscale + JPEG-encode a (optionally cropped) canvas
    //   pageContext()   - lightweight text context (route/title/PMC/site)
    // Uses $q (AngularJS promises) so resolutions integrate with the digest.
    function bdgtAssistantCapture($q) {
        var svc = {};
        var MAX_EDGE = 1568;          // Claude's recommended max image edge
        var HTML2CANVAS_URL = "https://cdnjs.cloudflare.com/ajax/libs/html2canvas/1.4.1/html2canvas.min.js";

        // ---- helpers (declared before use) ----

        function stopStream(stream) {
            if (stream && stream.getTracks) {
                stream.getTracks().forEach(function (t) { t.stop(); });
            }
        }

        function loadHtml2Canvas() {
            if (window.html2canvas) { return $q.when(window.html2canvas); }
            return $q(function (resolve, reject) {
                var s = document.createElement("script");
                s.src = HTML2CANVAS_URL;
                s.async = true;
                s.onload = function () {
                    if (window.html2canvas) {
                        resolve(window.html2canvas);
                    } else {
                        reject(new Error("html2canvas failed to initialize."));
                    }
                };
                s.onerror = function () { reject(new Error("Could not load the snapshot library (html2canvas).")); };
                document.head.appendChild(s);
            });
        }

        // ---- screen capture (native) ----
        svc.captureScreen = function () {
            if (!navigator.mediaDevices || !navigator.mediaDevices.getDisplayMedia) {
                return $q.reject(new Error("Screen capture isn't supported in this browser."));
            }
            var stream;
            return $q.when(navigator.mediaDevices.getDisplayMedia({ video: true, audio: false }))
                .then(function (s) {
                    stream = s;
                    var video = document.createElement("video");
                    video.srcObject = stream;
                    video.muted = true;
                    return $q(function (resolve, reject) {
                        video.onloadedmetadata = function () {
                            $q.when(video.play()).then(function () { resolve(video); }, reject);
                        };
                        setTimeout(function () { reject(new Error("Timed out reading the screen frame.")); }, 8000);
                    });
                })
                .then(function (video) {
                    var w = video.videoWidth, h = video.videoHeight;
                    var canvas = document.createElement("canvas");
                    canvas.width = w; canvas.height = h;
                    canvas.getContext("2d").drawImage(video, 0, 0, w, h);
                    stopStream(stream);
                    return canvas;
                })
                .catch(function (err) {
                    stopStream(stream);
                    throw err;
                });
        };

        // ---- in-app DOM snapshot (html2canvas, lazy-loaded) ----
        svc.captureApp = function () {
            return loadHtml2Canvas().then(function (h2c) {
                var target = document.querySelector("#app-budgeting") ||
                             document.querySelector(".rp-app-content") ||
                             document.body;
                return $q.when(h2c(target, { logging: false, useCORS: true, scale: 1, backgroundColor: "#ffffff" }));
            });
        };

        // ---- in-page region capture (draw a box on the CURRENT page) ----
        // clientRect: { x, y, w, h } in viewport (client) coordinates. Captures the
        // page via html2canvas and returns the canvas + a crop rect in document
        // coordinates. The widget itself is excluded from the capture.
        svc.captureRegion = function (clientRect) {
            return loadHtml2Canvas().then(function (h2c) {
                var sx = window.scrollX || window.pageXOffset || 0;
                var sy = window.scrollY || window.pageYOffset || 0;
                var crop = { x: clientRect.x + sx, y: clientRect.y + sy, w: clientRect.w, h: clientRect.h };
                var opts = {
                    logging: false,
                    useCORS: true,
                    scale: 1,
                    backgroundColor: "#ffffff",
                    ignoreElements: function (el) {
                        return el && el.classList && el.classList.contains("rp-bgt-assistant");
                    }
                };
                return $q.when(h2c(document.documentElement, opts)).then(function (canvas) {
                    return { canvas: canvas, crop: crop };
                });
            });
        };

        // ---- downscale + encode (optionally cropped) ----
        // crop (optional): { x, y, w, h } in source-canvas pixels.
        svc.encode = function (srcCanvas, crop) {
            var sx = 0, sy = 0, sw = srcCanvas.width, sh = srcCanvas.height;
            if (crop && crop.w > 2 && crop.h > 2) {
                sx = Math.max(0, crop.x); sy = Math.max(0, crop.y);
                sw = Math.min(crop.w, srcCanvas.width - sx);
                sh = Math.min(crop.h, srcCanvas.height - sy);
            }
            var scale = Math.min(1, MAX_EDGE / Math.max(sw, sh));
            var dw = Math.max(1, Math.round(sw * scale));
            var dh = Math.max(1, Math.round(sh * scale));
            var out = document.createElement("canvas");
            out.width = dw; out.height = dh;
            out.getContext("2d").drawImage(srcCanvas, sx, sy, sw, sh, 0, 0, dw, dh);
            var dataUrl = out.toDataURL("image/jpeg", 0.85);
            return { mediaType: "image/jpeg", dataUrl: dataUrl, data: dataUrl.split(",")[1] };
        };

        // ---- lightweight page context ----
        svc.pageContext = function () {
            var parts = [];
            try { if (location && location.href) { parts.push("url=" + location.href); } } catch (e) {}
            try { if (document.title) { parts.push("title=" + document.title); } } catch (e2) {}
            try {
                var ac = sessionStorage.getItem("AppContext");
                if (ac) {
                    var o = JSON.parse(ac);
                    if (o && o.PMCId) { parts.push("pmc=" + o.PMCId); }
                    if (o && o.siteId) { parts.push("site=" + o.siteId); }
                }
            } catch (e3) {}
            try {
                var bc = document.querySelector("rp-bdgt-breadcrumbs");
                if (bc) {
                    var t = (bc.textContent || "").replace(/\s+/g, " ").trim();
                    if (t) { parts.push("breadcrumb=" + t.slice(0, 200)); }
                }
            } catch (e4) {}
            return parts.join("; ");
        };

        return svc;
    }

    angular
        .module("budgeting")
        .factory("bdgtAssistantCapture", ["$q", bdgtAssistantCapture]);
})(angular);
