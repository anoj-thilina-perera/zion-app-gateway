const FILES = ["services.json", "routes.dev.json", "routes.qa.json"];
const NO_SERVICES = "{\n  \"Services\": {}\n}\n";
const NOT_A_BACKUP = "This file isn't a backup of the gateway.";
const MAX_SIZE = 5 * 1024 * 1024;

// Some editors change the line ends or put a byte order mark in front.
function plain(text) { return text.replace(/^\ufeff/, "").replace(/\r\n/g, "\n"); }
function today() {
  const d = new Date(), two = n => String(n).padStart(2, "0");
  return d.getFullYear() + two(d.getMonth() + 1) + two(d.getDate());
}
function save(text, name) {
  const url = URL.createObjectURL(new Blob([text], { type: "application/json" }));
  const a = document.createElement("a");
  a.href = url; a.download = name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export function createBackup({ h, request, errorText, render, focus, fmtDate, editor }) {
  // Every request keeps the state it started with, so after a reset its answer changes nothing.
  let state = fresh();
  function fresh() {
    return { loading: false, saved: null, error: null, backup: null, picked: {}, fileError: null, message: null, armed: false, timer: 0 };
  }

  async function download(name) {
    const st = state;
    if (st.loading) return;
    st.loading = true; st.saved = null; st.error = null;
    const res = await request("/versions/" + encodeURIComponent(name) + "/backup");
    if (st !== state) return;
    st.loading = false;
    if (res.status !== 200 || !res.body) st.error = errorText(res);
    else {
      save(JSON.stringify(res.body, null, 2) + "\n", "gateway-backup-" + name + "-" + today() + ".json");
      st.saved = { name, removed: res.body.removed };
    }
    render();
  }
  function downloadButton(name) {
    return h("button", { type: "button", "data-focus": "backup-" + name, text: "Download backup", onclick: () => download(name) });
  }
  function placesList(places) { return h("ul", { class: "attention" }, ...places.map(place => h("li", {}, h("code", { text: place })))); }
  function banner() {
    const { saved, error } = state;
    if (error) return h("div", { class: "banner danger", role: "alert" }, h("p", { text: error }));
    if (!saved) return null;
    return h("div", { class: "banner info", role: "status" }, h("p", { text: "The backup of version " + saved.name + " is in your downloads." }),
      saved.removed.length ? [h("p", { text: "These values aren't in it, because they may be secrets. After a restore, type them again:" }), placesList(saved.removed)] : null);
  }

  // Compared with the draft every time, because somebody can type in it while the backup is open.
  function filesOf(backup) {
    return FILES.map(name => {
      const text = backup.files[name], draft = editor.draftFile(name);
      if (text === undefined && draft.trim()) return { name, text: NO_SERVICES, note: "not in the backup, so all services would be removed", removes: true };
      const isSame = plain(text || "") === plain(draft);
      return { name, text, isSame, note: isSame ? "same as in the draft" : "different" };
    });
  }
  // Nobody should remove all services by accident, so that has to be ticked first.
  function isPicked(f) { return !f.isSame && (state.picked[f.name] ?? !f.removes); }
  function disarm(st) { clearTimeout(st.timer); st.armed = false; }

  async function choose(file) {
    const st = state;
    st.message = null; st.fileError = null;
    const fail = text => { if (st === state) { st.fileError = text; render(); } };
    if (file.size > MAX_SIZE) return fail("The backup is larger than 5 MB.");
    let content;
    try { content = JSON.parse(plain(await file.text())); } catch (e) { return fail(NOT_A_BACKUP); }
    const res = await request("/backup", content);
    if (res.status !== 200 || !res.body) return fail(errorText(res));
    if (!(await editor.openDraft()) || st !== state) return;
    st.backup = res.body; st.picked = {};
    render();
  }
  function close() {
    disarm(state);
    state.backup = null;
    focus("backup-file");
    render();
  }
  function takeOver() {
    const st = state, b = st.backup;
    if (editor.dirty() && !st.armed) {
      st.armed = true;
      st.timer = setTimeout(() => { if (st === state) { st.armed = false; render(); } }, 5000);
      render();
      return;
    }
    disarm(st);
    const files = Object.fromEntries(filesOf(b).filter(isPicked).map(f => [f.name, f.text]));
    st.backup = null;
    st.message = "The files are in the draft. Look at the changes below, check them, and publish.";
    editor.takeOver(files, "Restored from the backup of version " + b.version + " (" + fmtDate(b.createdAt) + ")");
  }

  function choosePanel() {
    return [state.message ? h("p", { role: "status", text: state.message }) : null,
      h("p", { class: "muted", text: "Choose a backup that was downloaded here. Nothing changes until you publish." }),
      h("div", { class: "field" }, h("label", { for: "backup-file", text: "Backup file" }),
        h("input", { type: "file", id: "backup-file", accept: ".json,application/json", "data-focus": "backup-file",
          onchange: e => { if (e.target.files[0]) choose(e.target.files[0]); } })),
      state.fileError ? h("p", { class: "error-text", role: "alert", text: state.fileError }) : null];
  }
  function restoreButtons(files) {
    if (files.every(f => f.isSame)) return [h("p", { text: "The backup is the same as the draft." }),
      h("div", { class: "form-actions" }, h("button", { type: "button", "data-focus": "restore-close", text: "Close", onclick: close }))];
    return h("div", { class: "form-actions" },
      h("button", { type: "button", class: "primary", "data-focus": "restore-apply", disabled: !files.some(isPicked), text: state.armed ? "Sure? Replace my changes" : "Put into the draft", onclick: takeOver }),
      h("button", { type: "button", "data-focus": "restore-close", text: "Cancel", onclick: close }));
  }
  function restorePanel() {
    const b = state.backup, title = h("h2", { text: "Restore a backup" });
    if (!b) return h("section", { class: "panel" }, title, ...choosePanel());
    const files = filesOf(b);
    return h("section", { class: "panel" }, title,
      h("p", { text: "Backup of version " + b.version + " from " + fmtDate(b.createdAt) + "." }),
      h("div", { class: "restore-files" }, ...files.map(f => h("label", { class: "check" },
        h("input", { type: "checkbox", "data-focus": "restore-" + f.name, checked: isPicked(f), disabled: f.isSame,
          onchange: e => { state.picked[f.name] = e.target.checked; disarm(state); render(); } }),
        h("code", { text: f.name }), h("span", { class: "muted", text: f.note })))),
      b.removed.length ? [h("p", { text: "These values aren't in the backup, because they may be secrets. Type them in the files before you publish:" }), placesList(b.removed)] : null,
      restoreButtons(files));
  }

  return { downloadButton, banner, restorePanel, reset() { disarm(state); state = fresh(); } };
}
