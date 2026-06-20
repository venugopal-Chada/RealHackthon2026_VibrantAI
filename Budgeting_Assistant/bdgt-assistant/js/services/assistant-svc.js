(function (angular) {
    "use strict";

    // Service for the Budgeting Assistant. Talks to the Phase 1 server endpoint
    // POST /api/budgeting/assistant/message. The conversation is stateless: the
    // caller round-trips the server's `messages` array on each turn.
    function bdgtAssistantSvc($http, $timeout, pubsub) {
        var svc = {},
            baseUrl = "/api/budgeting";

        // payload: { message?, messages?, confirm?: { toolUseId, approved } }
        svc.sendMessage = function (payload) {
            var promise = $http.post(baseUrl + "/assistant/message", payload || {});

            // OneSite shows a full-page route spinner for ANY non-GET request
            // (authentication.js publishes "os.httpRequestWait" with no opt-out). An
            // assistant turn is a long LLM round-trip, so that spinner would block the
            // whole page. Hide it right after it shows (the auth interceptor publishes
            // the show on a microtask, so a $timeout runs after it) — the widget shows
            // its own inline "typing" indicator instead. This mirrors how budgeting's
            // download-reports manages the same spinner for long operations.
            $timeout(function () {
                pubsub.publish("os.httpRequestcomplete");
            });

            return promise;
        };

        return svc;
    }

    angular
        .module("budgeting")
        .factory("bdgtAssistantSvc", ["$http", "$timeout", "pubsub", bdgtAssistantSvc]);
})(angular);
