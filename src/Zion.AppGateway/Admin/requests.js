const ERRORS = {
  NoAvailableDestinations: "No backend was available",
  Request: "The backend couldn't be reached",
  RequestTimedOut: "The backend took too long",
  RequestCanceled: "The caller left",
  ResponseBodyDestination: "The backend broke off its answer",
  ResponseBodyClient: "The caller left during the answer",
  RequestBodyClient: "The caller broke off the upload",
  RequestBodyCanceled: "The caller broke off the upload",
  RequestBodyDestination: "The backend broke off the upload",
};
const STATUSES = [["all", "All"], ["2xx", "2xx"], ["3xx", "3xx"], ["4xx", "4xx"], ["5xx", "5xx"], ["failed", "Failed or refused"]];
const TIMES = [["all", "All"], ["5", "Last 5 minutes"], ["15", "Last 15 minutes"]];
const PAGE = 100;

export function createRequests({ h, request, errorText, render, focus, fmtTime, wrapTable, th, matches, envMatch }) {
  // Every request keeps the state it started with, so after a reset its answer changes nothing.
  let state = fresh();
  function fresh() {
    return { list: null, error: null, loading: false, status: "all", time: "all", open: null, shown: PAGE, confirming: false, timer: 0 };
  }

  async function load() {
    const st = state;
    if (st.loading) return;
    st.loading = true;
    const res = await request("/requests");
    if (st !== state) return;
    st.loading = false;
    if (res.status !== 200 || !res.body) st.error = errorText(res);
    else { st.error = null; st.list = res.body; }
    render();
  }

  async function clearList() {
    const st = state;
    if (!st.confirming) {
      st.confirming = true;
      clearTimeout(st.timer);
      st.timer = setTimeout(() => { if (st === state) { st.confirming = false; render(); } }, 5000);
      render();
      return;
    }
    clearTimeout(st.timer);
    st.confirming = false;
    const res = await request("/requests/clear", {});
    if (st !== state) return;
    if (res.status !== 200 || !res.body) { st.error = errorText(res); render(); return; }
    // A list that is still on its way is from before the clearing, so it must not show up.
    state = { ...st, loading: false, open: null, shown: PAGE };
    await load();
  }

  function statusMatches(r, wanted) {
    if (wanted === "all") return true;
    return wanted === "failed" ? r.status >= 400 || !!r.error : Math.floor(r.status / 100) + "xx" === wanted;
  }
  function timeMatches(r, minutes) { return minutes === "all" || Date.now() - new Date(r.at).getTime() <= Number(minutes) * 60000; }
  function fmtTook(ms) { return ms < 1 ? "<1 ms" : ms < 999.5 ? Math.round(ms) + " ms" : (ms / 1000).toFixed(1) + " s"; }
  function toggle(id) {
    if (state.open === id) { state.open = null; focus("req-details-" + id); }
    else state.open = id;
    render();
  }

  function summary(shown, { requests, since, instance }) {
    const total = requests.length;
    return (shown === total ? "" : shown + " of ") + total + (total === 1 ? " request" : " requests") + ", since " + fmtTime(since) +
      ". Only from this gateway instance (" + instance + "), and only in its memory. Queries, headers and IP addresses are never kept, and values that look like secrets or personal data are [hidden].";
  }

  function row(r) {
    const open = state.open === r.id;
    return h("tr", {},
      h("td", { text: fmtTime(r.at) }),
      h("td", {}, h("span", { class: "methods", text: r.method }), h("code", { text: r.path })),
      h("td", { class: r.status >= 500 || r.error ? "red" : null, text: String(r.status) }),
      h("td", { class: "num", text: fmtTook(r.milliseconds) }),
      h("td", {}, r.route ? h("code", { text: r.route }) : h("span", { class: "muted", text: "no route matched" })),
      h("td", { text: r.answeredBy }),
      h("td", { class: "actions" }, h("button", { type: "button", "data-focus": "req-details-" + r.id, text: open ? "Close" : "Details", onclick: () => toggle(r.id) })));
  }
  function detailsRow(r) {
    const fields = [
      ["Error", ERRORS[r.error] ? ERRORS[r.error] + " (" + r.error + ")" : r.error],
      ["Backend", r.backend],
      ["API client", r.client],
      ["Reference", r.reference, " (on the error page and in the log)"],
      ["Trace ID", r.traceId, " (the backend and Application Insights have the same)"],
    ].filter(([, value]) => value);
    return h("tr", {}, h("td", { class: "lines", colspan: 7 }, h("dl", { class: "kv" },
      ...fields.flatMap(([label, value, hint]) => [h("dt", { text: label }), h("dd", {}, value, hint ? h("span", { class: "muted", text: hint }) : null)]))));
  }

  function view() {
    const st = state, all = st.list;
    const error = st.error ? h("div", { class: "banner danger", role: "alert" }, h("p", { text: st.error })) : null;
    if (!all) return h("div", {}, error || h("p", { class: "muted", text: "Loading the requests." }));
    if (!all.isOn) return h("div", {}, error, h("p", { text: "The list of requests is off, because Gateway:RecentRequests is 0." }));
    const list = all.requests.filter(r => envMatch(r.environment) && statusMatches(r, st.status) && timeMatches(r, st.time) &&
      matches(r.path, r.route, r.client, r.reference, r.traceId, r.answeredBy, r.method + " " + r.status));
    const toolbar = h("div", { class: "toolbar" },
      h("label", {}, h("span", { text: "Status" }),
        h("select", { "data-focus": "req-status", onchange: e => { st.status = e.target.value; render(); } },
          ...STATUSES.map(([v, label]) => h("option", { value: v, selected: st.status === v, text: label })))),
      h("label", {}, h("span", { text: "Time" }),
        h("select", { "data-focus": "req-time", onchange: e => { st.time = e.target.value; render(); } },
          ...TIMES.map(([v, label]) => h("option", { value: v, selected: st.time === v, text: label })))),
      h("button", { type: "button", "data-focus": "req-clear", text: st.confirming ? "Sure? Clear" : "Clear list", onclick: clearList }));
    const line = h("p", { class: "muted", text: summary(list.length, all) });
    const head = h("tr", {}, th("Time"), th("Request"), th("Status"), th("Took", true), th("Route"), th("Answered by"),
      h("th", { scope: "col" }, h("span", { class: "sr-only", text: "Details" })));
    const rows = [];
    for (const r of list.slice(0, st.shown)) {
      rows.push(row(r));
      if (st.open === r.id) rows.push(detailsRow(r));
    }
    if (!rows.length) rows.push(h("tr", {}, h("td", { class: "empty", colspan: 7, text: all.requests.length ? "Nothing matches the filter." : "No requests yet." })));
    const more = list.length > st.shown
      ? h("button", { class: "older", type: "button", "data-focus": "req-more", text: "Show " + PAGE + " more", onclick: () => { st.shown += PAGE; render(); } })
      : null;
    return h("div", {}, error, toolbar, line, wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows))), more);
  }

  return { view, load, reset() { clearTimeout(state.timer); state = fresh(); } };
}
