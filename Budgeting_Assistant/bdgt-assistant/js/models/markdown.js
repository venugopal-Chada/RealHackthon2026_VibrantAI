(function (angular) {
    "use strict";

    // Tiny, self-contained Markdown -> HTML renderer for the assistant's replies.
    // No external library (the vendor lib pipeline is unreliable). It HTML-escapes
    // the source first and only emits a small, known set of safe tags, so the
    // result is safe to mark trusted for ng-bind-html.
    //
    // Supports: headings (#..######), bold (**), italic (* or _), inline code (`),
    // links [text](http...), unordered + ordered lists, GitHub-style tables, and
    // paragraphs.
    function bdgtMarkdown($sce) {

        function escapeHtml(s) {
            return String(s)
                .replace(/&/g, "&amp;")
                .replace(/</g, "&lt;")
                .replace(/>/g, "&gt;");
        }

        // Inline formatting applied to already-escaped text.
        function inline(s) {
            return s
                .replace(/`([^`]+)`/g, "<code>$1</code>")
                .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
                .replace(/(^|[^*])\*([^*\n]+)\*(?!\*)/g, "$1<em>$2</em>")
                .replace(/(^|[^_\w])_([^_\n]+)_(?![_\w])/g, "$1<em>$2</em>")
                .replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, function (m, text, url) {
                    // Only allow http/https links (url is already HTML-escaped).
                    if (!/^https?:\/\//i.test(url)) { return text; }
                    return '<a href="' + url + '" target="_blank" rel="noopener noreferrer">' + text + "</a>";
                });
        }

        function splitRow(line) {
            var s = line.trim().replace(/^\|/, "").replace(/\|$/, "");
            return s.split("|").map(function (c) { return c.trim(); });
        }

        function isTableStart(lines, i) {
            return i + 1 < lines.length &&
                /\|/.test(lines[i]) &&
                /-/.test(lines[i + 1]) &&
                /^[\s|:-]+$/.test(lines[i + 1]);
        }

        function renderTable(header, rows) {
            var th = header.map(function (c) { return "<th>" + inline(c) + "</th>"; }).join("");
            var body = rows.map(function (r) {
                var tds = "";
                for (var j = 0; j < header.length; j++) {
                    tds += "<td>" + inline(r[j] !== undefined ? r[j] : "") + "</td>";
                }
                return "<tr>" + tds + "</tr>";
            }).join("");
            return '<div class="rpa-tablewrap"><table class="rpa-table"><thead><tr>' +
                th + "</tr></thead><tbody>" + body + "</tbody></table></div>";
        }

        function toHtml(text) {
            if (!text) { return ""; }
            var lines = escapeHtml(text).replace(/\r\n/g, "\n").split("\n");
            var out = [];
            var i = 0;

            while (i < lines.length) {
                var line = lines[i];

                // Table
                if (isTableStart(lines, i)) {
                    var header = splitRow(line);
                    i += 2;
                    var rows = [];
                    while (i < lines.length && /\|/.test(lines[i]) && lines[i].trim() !== "") {
                        rows.push(splitRow(lines[i]));
                        i++;
                    }
                    out.push(renderTable(header, rows));
                    continue;
                }

                // Heading
                var h = line.match(/^\s*(#{1,6})\s+(.*)$/);
                if (h) {
                    out.push('<div class="rpa-h rpa-h' + h[1].length + '">' + inline(h[2]) + "</div>");
                    i++;
                    continue;
                }

                // Unordered list
                if (/^\s*[-*+]\s+/.test(line)) {
                    var ul = [];
                    while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) {
                        ul.push("<li>" + inline(lines[i].replace(/^\s*[-*+]\s+/, "")) + "</li>");
                        i++;
                    }
                    out.push("<ul>" + ul.join("") + "</ul>");
                    continue;
                }

                // Ordered list
                if (/^\s*\d+\.\s+/.test(line)) {
                    var ol = [];
                    while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) {
                        ol.push("<li>" + inline(lines[i].replace(/^\s*\d+\.\s+/, "")) + "</li>");
                        i++;
                    }
                    out.push("<ol>" + ol.join("") + "</ol>");
                    continue;
                }

                // Blank line
                if (/^\s*$/.test(line)) { i++; continue; }

                // Paragraph (gather consecutive plain lines)
                var para = [];
                while (i < lines.length &&
                       !/^\s*$/.test(lines[i]) &&
                       !/^\s*#{1,6}\s+/.test(lines[i]) &&
                       !/^\s*[-*+]\s+/.test(lines[i]) &&
                       !/^\s*\d+\.\s+/.test(lines[i]) &&
                       !isTableStart(lines, i)) {
                    para.push(inline(lines[i]));
                    i++;
                }
                out.push("<p>" + para.join("<br>") + "</p>");
            }

            return out.join("");
        }

        return {
            // Returns a trusted-HTML value suitable for ng-bind-html.
            render: function (text) {
                return $sce.trustAsHtml(toHtml(text));
            }
        };
    }

    angular
        .module("budgeting")
        .factory("bdgtMarkdown", ["$sce", bdgtMarkdown]);
})(angular);
