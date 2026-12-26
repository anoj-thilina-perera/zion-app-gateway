import { readServices, writeServices, hasComments, serviceProblems, diffLines, shortDiff } from "/gateway/admin/draft.js";

const FILES = ["services.json", "routes.dev.json", "routes.qa.json"];
const RULES = [["RedirectBarePath", "Send /path on to /path/ (for a UI)"], ["KeepPrefix", "Keep the full path"],
  ["RequireToken", "Needs a token"], ["RequireApiKey", "Needs an API key"]];
const DISABLED = "Disabled", OFF_IN = [["", "No"], ["dev", "In dev"], ["qa", "In QA"], ["true", "In dev and QA"]];

const norm = s => s == null ? "" : String(s);

/** What changed in one file. */
export function diffBlock(h, name, before, after) {
  return h("div", { class: "diff" }, h("h3", { class: "diff-file" }, h("code", { text: name })),
    ...shortDiff(diffLines(norm(before), norm(after))).map(l => {
      if (l.kind === "gap") return h("div", { class: "diff-line diff-gap", text: "… " + l.count + " equal lines" });
      const sign = l.kind === "added" ? "+ " : l.kind === "removed" ? "- " : "  ";
      return h("div", { class: "diff-line diff-" + l.kind, text: sign + l.text });
    }));
}

export function createEditor({ h, request, errorText, render, getData, reload, focus }) {
  let draft = null, form = null, note = "", problems = null, error = null, message = null, servicesError = null;
  let busy = false, waiting = null, waitMeta = null, waitTimer = null, waitSeq = 0, done = null;
  let armed = null, armedTimer = null, diffTimer = null, diffBox = null;
  let closedFiles = new Set(FILES), mapCache = { key: null }, epoch = 0;

  function isOn() { const d = getData(); return !!(d && d.editing && d.editing.isOn); }
  function changedFiles() { return draft ? FILES.filter(f => norm(draft.files[f]) !== norm(draft.base.files[f])) : []; }
  function dirty() { return changedFiles().length > 0; }
  function typing() {
    const el = document.activeElement;
    if (!el || el.id === "filter") return false;
    if (el.tagName === "TEXTAREA") return true;
    if (el.tagName !== "INPUT") return false;
    return !["checkbox", "radio", "button", "submit", "file"].includes((el.getAttribute("type") || "text").toLowerCase());
  }
  function clearArmed() { if (armedTimer) clearTimeout(armedTimer); armedTimer = null; armed = null; }
  function twoLabel(id, label, alt) { return armed === id ? alt : label; }
  function twoStep(id, action) {
    if (armed === id) { clearArmed(); action(); return; }
    clearArmed();
    armed = id;
    armedTimer = setTimeout(() => { armedTimer = null; armed = null; if (!typing()) render(); }, 5000);
    render();
  }
  function invalidateMaps() { mapCache = { key: null }; }
  function readList(text) { return text == null || String(text).trim() === "" ? [] : readServices(String(text)); }
  function lines(text) { return String(text || "").split(/\r?\n/).map(s => s.trim()).filter(Boolean); }
  function stopWaitTimer() { if (waitTimer) clearTimeout(waitTimer); waitTimer = null; }
  function problemBanner(info) {
    return h("div", { class: "banner danger", role: "alert" }, h("p", { text: info.text }),
      info.link ? h("p", {}, h("a", { href: "#changes", text: "Edit the file" })) : null);
  }

  async function loadDraft() {
    if (draft) return true;
    if (busy) return false;
    const e = epoch;
    busy = true; servicesError = null;
    const res = await request("/files");
    if (e !== epoch) return false;
    busy = false;
    if (res.status === 200 && res.body && res.body.files) {
      const f = res.body.files;
      draft = { version: res.body.version == null ? null : res.body.version, base: { files: { ...f } }, files: { ...f } };
      closedFiles = new Set(FILES); invalidateMaps();
      return true;
    }
    servicesError = { text: errorText(res), link: false }; render();
    return false;
  }

  async function openDraft() { return !!draft || await loadDraft(); }
  function draftFile(name) { return draft ? norm(draft.files[name]) : ""; }
  function takeOver(files, newNote) {
    if (!draft) return;
    Object.assign(draft.files, files);
    note = newNote;
    closedFiles = new Set(FILES.filter(f => !Object.hasOwn(files, f)));
    form = null; problems = null; error = null; message = null; servicesError = null; done = null;
    clearArmed(); invalidateMaps();
    render();
  }

  function rulesFrom(meta) {
    const out = {};
    for (const [name] of RULES) {
      const key = Object.keys(meta).find(k => k.toLowerCase() === name.toLowerCase()), initial = key !== undefined ? String(meta[key]) : null;
      out[name] = { key: key !== undefined ? key : name, initial, on: initial !== null && initial.toLowerCase() === "true", touched: false };
    }
    return out;
  }
  function formFrom(svc, mode, focusBack) {
    const meta = svc.metadata || {};
    const isKey = (k, name) => k.toLowerCase() === name.toLowerCase();
    // Another value than those in the list stays with the other settings, where it can be corrected.
    const offKey = Object.keys(meta).find(k => isKey(k, DISABLED) && OFF_IN.some(([v]) => v && v === meta[k].toLowerCase()));
    const others = Object.keys(meta).filter(k => k !== offKey && !RULES.some(([n]) => isKey(k, n))).map(k => k + "=" + meta[k]);
    return { mode, focusBack, name: svc.name, path: svc.path || "", dev: (svc.dev || []).join("\n"), qa: (svc.qa || []).join("\n"),
      offKey: offKey || DISABLED, off: offKey ? meta[offKey].toLowerCase() : "", rules: rulesFrom(meta), meta: others.join("\n"), order: Object.keys(meta), problems: [] };
  }
  async function openAdd() {
    if (busy) return;
    servicesError = null;
    if (!draft && !(await loadDraft())) return;
    form = formFrom({ name: "", path: "", dev: [], qa: [], metadata: {} }, "add", "add-service");
    focus("form-name");
    render();
  }
  async function openEdit(name) {
    if (busy) return;
    servicesError = null;
    if (!draft && !(await loadDraft())) return;
    let list;
    try { list = readList(draft.files["services.json"]); }
    catch (e) { servicesError = { text: e.message, link: true }; render(); return; }
    const svc = list.find(s => s.name === name);
    if (!svc) { servicesError = { text: "The service isn't in the draft any more.", link: true }; render(); return; }
    form = formFrom(svc, "edit", "edit-" + name);
    focus("form-path");
    render();
  }
  function closeForm() { if (!form) return; const back = form.focusBack; form = null; focus(back); render(); }

  function fld(labelText, input) { return h("div", { class: "field" }, h("label", { for: input.id, text: labelText }), input); }
  function formPanel() {
    const f = form, text = draft ? norm(draft.files["services.json"]) : "";
    let comments = false; try { comments = hasComments(text); } catch (e) { comments = false; }
    const rules = RULES.map(([name, label]) => {
      const r = f.rules[name], id = "rule-" + name;
      return h("label", { class: "check", for: id }, h("input", { id, type: "checkbox", checked: r.on, "data-focus": "form-" + name, onchange: e => { r.on = e.target.checked; r.touched = true; } }), h("span", { text: label }));
    });
    const hint = h("p", { class: "muted", id: "form-backends-hint", text: "One address per line. Leave it empty if the service isn't there." });
    const nameIn = h("input", { id: "form-name", type: "text", value: f.name, readonly: f.mode === "edit", "data-focus": "form-name", oninput: e => { f.name = e.target.value; } });
    const pathIn = h("input", { id: "form-path", type: "text", value: f.path, "data-focus": "form-path", oninput: e => { f.path = e.target.value; } });
    const devIn = h("textarea", { id: "form-dev", rows: 3, "data-focus": "form-dev", "aria-describedby": "form-backends-hint", oninput: e => { f.dev = e.target.value; } }, f.dev);
    const qaIn = h("textarea", { id: "form-qa", rows: 3, "data-focus": "form-qa", "aria-describedby": "form-backends-hint", oninput: e => { f.qa = e.target.value; } }, f.qa);
    const metaIn = h("textarea", { id: "form-meta", rows: 3, "data-focus": "form-meta", "aria-describedby": "form-meta-hint", oninput: e => { f.meta = e.target.value; } }, f.meta);
    return h("form", { class: "panel editor-form", autocomplete: "off", onsubmit: e => { e.preventDefault(); submitForm(); } },
      h("h2", { text: f.mode === "add" ? "Add a service" : "Edit " + f.name }),
      fld("Name", nameIn), fld("Path", pathIn), fld("Backends in dev", devIn), fld("Backends in QA", qaIn), hint,
      fld("Turned off", h("select", { id: "form-off", "data-focus": "form-off", "aria-describedby": "form-off-hint", onchange: e => { f.off = e.target.value; } },
        ...OFF_IN.map(([value, label]) => h("option", { value, selected: f.off === value, text: label })))),
      h("p", { class: "muted", id: "form-off-hint", text: "Then the gateway answers 503 itself, and the backends get no requests." }),
      h("fieldset", { class: "rules" }, h("legend", { text: "Rules" }), ...rules),
      fld("More settings", metaIn),
      h("p", { class: "muted", id: "form-meta-hint", text: "For example CacheSeconds=60 or Cors=<rule name>" }),
      comments ? h("p", { class: "muted", text: "The comments in services.json get lost with this form. To keep them, edit the file under Changes." }) : null,
      f.problems.length ? h("ul", { class: "problems", role: "alert" }, ...f.problems.map(p => h("li", { text: p }))) : null,
      h("div", { class: "form-actions" }, h("button", { type: "submit", class: "primary", "data-focus": "form-submit", text: "Add to changes" }),
        h("button", { type: "button", "data-focus": "form-cancel", text: "Cancel", onclick: closeForm })));
  }

  function submitForm() {
    const f = form;
    if (!f || !draft) return;
    let list; try { list = readList(draft.files["services.json"]); }
    catch (e) { servicesError = { text: e.message, link: true }; render(); return; }
    const typed = new Map(), own = [];
    for (const raw of String(f.meta).split(/\r?\n/)) {
      const line = raw.trim(); if (!line) continue;
      const i = line.indexOf("=");
      if (i < 0) { own.push("Write '" + line + "' as Name=value."); continue; }
      typed.set(line.slice(0, i).trim(), line.slice(i + 1).trim());
    }
    for (const [name] of RULES) {
      const r = f.rules[name];
      if (r.touched) { if (r.on) typed.set(r.key, "true"); } else if (r.initial != null) typed.set(r.key, r.initial);
    }
    if (f.off) typed.set(f.offKey, f.off);
    const order = [...new Set([...f.order.filter(k => typed.has(k)), ...typed.keys()])];
    const meta = Object.fromEntries(order.map(k => [k, typed.get(k)]));
    const service = { name: f.name.trim(), path: f.path.trim(), dev: lines(f.dev), qa: lines(f.qa), metadata: meta };
    const others = f.mode === "edit" ? list.filter(s => s.name !== f.name).map(s => s.name) : list.map(s => s.name);
    const all = serviceProblems(service, others).concat(own).map(String);
    if (all.length) { f.problems = all; render(); return; }
    if (f.mode === "edit") {
      const i = list.findIndex(s => s.name === f.name);
      if (i >= 0) list[i] = service; else list.push(service);
    } else list.push(service);
    draft.files["services.json"] = writeServices(list);
    const back = f.focusBack;
    form = null; invalidateMaps(); focus(back); render();
  }

  function svcMaps() {
    if (!draft) return { base: new Map(), draft: new Map(), error: null };
    const bt = norm(draft.base.files["services.json"]), dt = norm(draft.files["services.json"]), key = bt + "\u0000" + dt;
    if (mapCache.key === key) return mapCache;
    try { mapCache = { key, base: new Map(readList(bt).map(s => [s.name, s])), draft: new Map(readList(dt).map(s => [s.name, s])), error: null }; }
    catch (e) { mapCache = { key, base: new Map(), draft: new Map(), error: e.message }; }
    return mapCache;
  }
  function serviceInfo(name) {
    const m = svcMaps();
    if (!draft || m.error) return { badge: null, removed: false };
    if (!m.draft.has(name)) return { badge: "removed", removed: true };
    const b = m.base.get(name), d = m.draft.get(name);
    return { badge: !b || JSON.stringify(b) !== JSON.stringify(d) ? "changed" : null, removed: false };
  }
  function servicesTop() {
    if (!isOn()) return [];
    const out = [];
    if (form) out.push(formPanel());
    if (servicesError) out.push(problemBanner(servicesError));
    const m = draft ? svcMaps() : null;
    if (m && m.error && !servicesError) out.push(problemBanner({ text: m.error, link: true }));
    if (dirty()) out.push(h("p", { class: "muted line-above", text: "Badges mark changes that aren't published yet." }));
    out.push(h("div", { class: "toolbar" }, h("button", { type: "button", "data-focus": "add-service", text: "Add service", onclick: openAdd })));
    return out;
  }
  async function removeAction(name) {
    if (busy) return;
    servicesError = null;
    if (!draft && !(await loadDraft())) return;
    try { draft.files["services.json"] = writeServices(readList(draft.files["services.json"]).filter(s => s.name !== name)); invalidateMaps(); }
    catch (e) { servicesError = { text: e.message, link: true }; }
    render();
  }
  function keepService(name) {
    if (!draft) return;
    try {
      const baseList = readList(draft.base.files["services.json"]), list = readList(draft.files["services.json"]);
      const bi = baseList.findIndex(s => s.name === name);
      if (bi < 0) return;
      const i = list.findIndex(s => s.name === name);
      if (i >= 0) list[i] = baseList[bi]; else list.splice(Math.min(bi, list.length), 0, baseList[bi]);
      draft.files["services.json"] = writeServices(list); invalidateMaps();
    } catch (e) { servicesError = { text: e.message, link: true }; }
    render();
  }
  function actionsCell(name, removed) {
    const td = h("td", { class: "actions" });
    if (removed) { td.append(h("button", { type: "button", "data-focus": "keep-" + name, text: "Keep", onclick: () => keepService(name) })); return td; }
    const go = () => twoStep("remove-" + name, () => removeAction(name));
    td.append(h("button", { type: "button", "data-focus": "edit-" + name, text: "Edit", onclick: () => openEdit(name) }), " ",
      h("button", { type: "button", "data-focus": "remove-" + name, text: twoLabel("remove-" + name, "Remove", "Sure? Remove"),
        onclick: () => { if (!armed && !draft) { if (busy) return; loadDraft().then(ok => { if (ok) go(); }); } else go(); } }));
    return td;
  }
  function addresses(list) {
    return !list || !list.length ? h("span", { class: "muted", text: "-" }) : h("div", {}, ...list.map(a => h("div", { class: "addr", text: a })));
  }
  function newServiceRows(names) {
    if (!isOn()) return [];
    const m = svcMaps(), out = [];
    if (m.error) return [];
    for (const [name, svc] of m.draft) {
      if (m.base.has(name) || names.includes(name)) continue;
      out.push(h("tr", {}, h("td", {}, h("code", { text: svc.name }), h("span", { class: "badge state-badge", text: "new" })),
        h("td", {}, h("code", { text: svc.path })), h("td", {}, addresses(svc.dev)), h("td", {}, addresses(svc.qa)),
        h("td", {}), h("td", {}), h("td", {}), h("td", {}), actionsCell(svc.name, false)));
    }
    return out;
  }

  function statusBanners() {
    const out = [];
    if (waiting) out.push(h("div", { class: "banner info", role: "status" }, h("p", { text: "Version " + waiting + " is published. The gateway takes it over…" })));
    else if (done) out.push(h("div", { class: "banner info", role: "status" }, h("p", { text: done })));
    if (message) out.push(h("div", { class: "banner info", role: "status" }, h("p", { text: message })));
    if (error != null || problems != null) {
      if (error == null && problems && problems.length === 0) out.push(h("div", { class: "banner info", role: "status" }, h("p", { text: "No problems found." })));
      else out.push(h("div", { class: "banner danger" },
        h("p", { role: "alert", text: error != null ? error : "These files can't be published:" }),
        problems && problems.length ? h("ul", {}, ...problems.map(p => h("li", { text: p }))) : null));
    }
    return out;
  }

  function diffContent() {
    const changed = changedFiles();
    if (!changed.length) return [h("p", { class: "muted", text: "Nothing is changed." })];
    return changed.map(name => diffBlock(h, name, draft.base.files[name], draft.files[name]));
  }
  function updateDiff() { if (diffBox && diffBox.isConnected) diffBox.replaceChildren(...diffContent()); }
  function queueDiff() {
    if (diffTimer) clearTimeout(diffTimer);
    diffTimer = setTimeout(() => { diffTimer = null; updateDiff(); }, 200);
  }
  function updateNavCount() {
    const link = document.querySelector('[data-focus="nav-changes"]');
    if (!link) return;
    const count = changedFiles().length;
    let span = link.querySelector(".count");
    if (!count) { if (span) span.remove(); return; }
    if (!span) { span = h("span", { class: "count" }); link.append(span); }
    span.textContent = String(count);
  }
  function filesPanel() {
    const details = FILES.map(name => {
      const id = "file-" + name;
      return h("details", { class: "file", "data-focus": "details-" + name, open: !closedFiles.has(name),
        ontoggle: e => { if (e.target.open) closedFiles.delete(name); else closedFiles.add(name); } },
        h("summary", { "data-focus": "summary-" + name }, h("code", { text: name })),
        h("label", { class: "sr-only", for: id, text: name }),
        h("textarea", { id, class: "code", spellcheck: "false", rows: 18, "data-focus": "file-input-" + name,
          oninput: e => { if (draft) { draft.files[name] = e.target.value; queueDiff(); updateNavCount(); } } }, norm(draft.files[name])));
    });
    return h("section", { class: "panel" }, h("h2", { text: "Files" }), ...details);
  }
  function diffPanel() {
    diffBox = h("div", {}, ...diffContent());
    return h("section", { class: "panel" }, h("h2", { text: "What changes" }), diffBox);
  }
  function payloadFiles() {
    const out = {};
    for (const name of FILES) {
      const text = norm(draft.files[name]);
      if (name === "services.json" && text === "") continue;
      out[name] = text;
    }
    return out;
  }
  function setError(res) {
    error = errorText(res);
    problems = res && res.body && Array.isArray(res.body.problems) ? res.body.problems.map(String) : null;
  }
  async function openChanges() {
    if (busy) return;
    servicesError = null;
    if (!draft && !(await loadDraft())) return;
    closedFiles = new Set(FILES); focus("summary-services.json"); render();
  }
  function discardChanges() {
    draft = null; form = null; note = ""; error = null; problems = null; message = null;
    closedFiles = new Set(FILES); invalidateMaps(); render();
  }
  async function onCheck() {
    if (busy || !draft) return;
    const e = epoch;
    busy = true; error = null; message = null; problems = null;
    const res = await request("/check", { files: payloadFiles() });
    if (e !== epoch) return;
    busy = false;
    if (res.status === 200 && res.body) problems = Array.isArray(res.body.problems) ? res.body.problems.map(String) : [];
    else setError(res);
    render();
  }
  async function onPublish() {
    if (busy || !draft) return;
    if (!dirty()) { message = "Nothing is changed."; error = null; problems = null; render(); return; }
    const e = epoch;
    busy = true; error = null; message = null; problems = null;
    const sent = { ...draft.files }, body = { after: draft.version, note: note === "" ? null : note, files: payloadFiles() };
    const res = await request("/versions", body);
    if (e !== epoch) return;
    busy = false;
    if (res.status === 200 && res.body && res.body.version) {
      const v = res.body.version;
      // Whatever was typed in the meantime is the next change.
      draft.version = v; draft.base = { files: sent }; note = ""; invalidateMaps();
      if (!dirty() && !form) { draft = null; closedFiles = new Set(FILES); }
      startWaiting(v);
    } else setError(res);
    render();
  }
  function startWaiting(version) {
    stopWaitTimer();
    waitSeq += 1;
    waiting = version; done = null;
    const cfg = (getData() || {}).config || {}, token = waitSeq;
    waitMeta = { token, startedAt: Date.now(), before: cfg.refused ? cfg.refused.at : null };
    waitTimer = setTimeout(() => pollWait(token), 1000);
  }
  async function pollWait(token) {
    waitTimer = null;
    if (token !== waitSeq || !waiting) return;
    if (typing()) { waitTimer = setTimeout(() => pollWait(token), 1000); return; }
    await reload();
    if (token !== waitSeq || !waiting) return;
    const cfg = (getData() || {}).config || {}, v = waiting, refused = cfg.refused;
    const at = refused && refused.at != null ? Date.parse(refused.at) : NaN;
    const after = refused && (refused.at !== waitMeta.before || (!Number.isNaN(at) && at >= waitMeta.startedAt - 1500));
    if (cfg.version === v && cfg.from === "storage") finishWait("Version " + v + " is in use.");
    else if (after) finishWait("The gateway refused version " + v + ". The reasons are above.");
    else if (Date.now() - waitMeta.startedAt >= 30000) finishWait("Version " + v + " is published, but this gateway doesn't use it yet. Look at Versions.");
    else waitTimer = setTimeout(() => pollWait(token), 1000);
  }
  function finishWait(text) { waiting = null; waitMeta = null; done = text; waitSeq += 1; render(); }
  function publishPanel() {
    const noteIn = h("input", { id: "note", type: "text", maxlength: 200, placeholder: "What changes, and why", value: note, "data-focus": "note", oninput: e => { note = e.target.value; } });
    return h("section", { class: "panel" }, h("h2", { text: "Publish" }), ...statusBanners(), fld("Note", noteIn),
      h("div", { class: "form-actions" },
        h("button", { type: "button", "data-focus": "check", text: "Check", onclick: onCheck }),
        h("button", { type: "button", class: "primary", "data-focus": "publish", text: "Publish version", onclick: onPublish }),
        h("button", { type: "button", "data-focus": "discard", text: twoLabel("discard", "Discard changes", "Sure? Discard"), onclick: () => twoStep("discard", discardChanges) })));
  }
  function changesView() {
    const out = [];
    if (!draft) {
      out.push(...statusBanners());
      if (servicesError) out.push(problemBanner(servicesError));
      out.push(h("section", { class: "panel" }, h("p", { text: "Nothing is changed. Add or edit a service, or edit the files as text." }),
        h("div", { class: "toolbar" }, h("button", { type: "button", "data-focus": "edit-files", text: "Edit the files", onclick: openChanges }))));
      return h("div", {}, ...out);
    }
    out.push(h("p", { class: "muted line-above", text: draft.version == null ? "Based on the files that the gateway uses now, because nothing is published yet." : "Based on version " + draft.version + "." }));
    out.push(filesPanel(), diffPanel(), publishPanel());
    return h("div", {}, ...out);
  }
  function useVersionButton(version, after, loadVersions) {
    return h("button", { type: "button", "data-focus": "use-" + version, text: twoLabel("use-" + version, "Use this version", "Sure? Use " + version),
      onclick: () => twoStep("use-" + version, () => useVersionNow(version, after, loadVersions)) });
  }
  async function useVersionNow(version, after, loadVersions) {
    if (busy) return;
    const e = epoch;
    busy = true; error = null; problems = null; message = null; render();
    const res = await request("/use", { after, version });
    if (e !== epoch) return;
    busy = false;
    if (res.status === 200 && res.body && res.body.version) startWaiting(res.body.version); else setError(res);
    render();
    if (typeof loadVersions === "function") loadVersions();
  }
  function lockButton(lockFn) {
    return h("button", { type: "button", "data-focus": "lock", text: twoLabel("lock", "Lock", "Sure? Discard and lock"),
      onclick: () => { if (dirty()) twoStep("lock", lockFn); else { clearArmed(); lockFn(); } } });
  }
  function viewChanged() {
    stopWaitTimer(); waitSeq += 1;
    waiting = null; waitMeta = null; done = null; error = null; problems = null; message = null;
    clearArmed(); if (diffTimer) clearTimeout(diffTimer);
    diffTimer = null; diffBox = null;
  }
  function reset() {
    stopWaitTimer(); waitSeq += 1;
    draft = null; form = null; note = ""; problems = null; error = null; message = null;
    busy = false; waiting = null; waitMeta = null; done = null;
    clearArmed(); if (diffTimer) clearTimeout(diffTimer);
    diffTimer = null; diffBox = null; closedFiles = new Set(FILES); servicesError = null;
    invalidateMaps(); epoch += 1;
  }

  window.addEventListener("beforeunload", e => { if (dirty() || form) { e.preventDefault(); e.returnValue = ""; } });

  return {
    isOn, typing, dirty, reset, viewChanged, lockButton, servicesTop, serviceInfo, actionsCell, newServiceRows,
    changesView, versionsBanner: statusBanners, useVersionButton, openDraft, draftFile, takeOver,
    navCount() { const n = changedFiles().length; return n || null; },
  };
}
