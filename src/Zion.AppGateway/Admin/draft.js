// Draft logic for the admin page: JSONC reading and writing of services.json, checks and diffs.

function stripJsonc(text) {
  let out = "", i = 0; const n = text.length;
  while (i < n) {
    const c = text[i];
    if (c === "\"") {
      let j = i + 1;
      while (j < n) { if (text[j] === "\\") { j += 2; continue; } if (text[j] === "\"") { j++; break; } j++; }
      out += text.slice(i, j); i = j;
    } else if (c === "/" && text[i + 1] === "/") {
      let j = i + 2; while (j < n && text[j] !== "\n" && text[j] !== "\r") j++;
      out += " ".repeat(j - i); i = j;
    } else if (c === "/" && text[i + 1] === "*") {
      let j = i + 2; while (j < n && !(text[j] === "*" && text[j + 1] === "/")) j++;
      j = Math.min(n, j + 2); out += text.slice(i, j).replace(/[^\r\n]/g, " "); i = j;
    } else if (c === ",") {
      let j = i + 1;
      for (;;) {
        while (j < n && /\s/.test(text[j])) j++;
        if (text[j] === "/" && text[j + 1] === "/") { while (j < n && text[j] !== "\n" && text[j] !== "\r") j++; continue; }
        if (text[j] === "/" && text[j + 1] === "*") { j += 2; while (j < n && !(text[j] === "*" && text[j + 1] === "/")) j++; j = Math.min(n, j + 2); continue; }
        break;
      }
      out += text[j] === "]" || text[j] === "}" ? " " : ","; i++;
    } else { out += c; i++; }
  }
  return out;
}
export function parseJsonc(text) {
  const clean = stripJsonc(String(text == null ? "" : text));
  try { return JSON.parse(clean); } catch (e) {
    const msg = String(e && e.message || e);
    const m = /\(line (\d+) column \d+\)/.exec(msg), p = m ? null : /at position (\d+)/.exec(msg);
    const line = m ? Number(m[1]) : p ? 1 + (clean.slice(0, Number(p[1])).match(/\n/g) || []).length : 0;
    throw new Error(line ? "line " + line + ": " + msg : msg);
  }
}
export function hasComments(text) {
  try {
    const s = String(text == null ? "" : text);
    for (let i = 0; i < s.length; i++) {
      if (s[i] === "\"") {
        for (i++; i < s.length; i++) { if (s[i] === "\\") i++; else if (s[i] === "\"") break; }
      } else if (s[i] === "/" && (s[i + 1] === "/" || s[i + 1] === "*")) return true;
    }
    return false;
  } catch (e) { return false; }
}
function isObject(v) { return typeof v === "object" && v !== null && !Array.isArray(v); }
function findKey(obj, lower) { for (const k of Object.keys(obj)) if (k.toLowerCase() === lower) return k; return null; }
function textOf(v) { return typeof v === "string" ? v : typeof v === "object" && v !== null ? JSON.stringify(v) : String(v); }

export function readServices(text) {
  if (text == null || String(text).trim() === "") return [];
  const root = parseJsonc(text);
  if (!isObject(root)) throw new Error("The file must hold an object.");
  const key = findKey(root, "services");
  const other = Object.keys(root).find(k => k !== key);
  if (other !== undefined) throw new Error("The file has a section '" + other + "' that this form doesn't know. Edit the file instead.");
  if (key === null) return [];
  if (!isObject(root[key])) throw new Error("Services must be an object.");
  const services = [];
  for (const [name, value] of Object.entries(root[key])) {
    if (!isObject(value)) throw new Error("Service '" + name + "' must be an object.");
    let path = "", dev = [], qa = [], backends, metadataRaw;
    for (const [k, v] of Object.entries(value)) {
      const lk = k.toLowerCase();
      if (lk === "path") path = textOf(v);
      else if (lk === "backends") backends = v;
      else if (lk === "metadata") metadataRaw = v;
      else throw new Error("Service '" + name + "' has a setting '" + k + "' that this form doesn't know. Edit the file instead.");
    }
    if (backends !== undefined) {
      if (!isObject(backends)) throw new Error("Service '" + name + "' must have an object for Backends.");
      for (const [k, v] of Object.entries(backends)) {
        const lk = k.toLowerCase(), list = v == null ? [] : Array.isArray(v) ? v.map(textOf) : [textOf(v)];
        if (lk === "dev") dev = list; else if (lk === "qa") qa = list;
        else throw new Error("Service '" + name + "' has backends for '" + k + "' that this form doesn't know. Edit the file instead.");
      }
    }
    if (metadataRaw !== undefined && !isObject(metadataRaw)) throw new Error("Service '" + name + "' has a Metadata that isn't an object.");
    const metadata = metadataRaw === undefined ? {} : Object.fromEntries(Object.entries(metadataRaw).map(([k, v]) => [k, textOf(v)]));
    services.push({ name, path, dev, qa, metadata });
  }
  return services;
}
function addrList(list) {
  return list.length === 1 ? JSON.stringify(list[0]) : "[ " + list.map(x => JSON.stringify(x)).join(", ") + " ]";
}
export function writeServices(services) {
  if (!services || services.length === 0) return "{\n  \"Services\": {}\n}\n";
  const lines = ["{", "  \"Services\": {"];
  services.forEach((s, i) => {
    lines.push("    " + JSON.stringify(s.name) + ": {");
    lines.push("      \"Path\":     " + JSON.stringify(s.path == null ? "" : String(s.path)) + ",");
    const bits = [];
    if (s.dev && s.dev.length) bits.push("\"dev\": " + addrList(s.dev));
    if (s.qa && s.qa.length) bits.push("\"qa\": " + addrList(s.qa));
    const meta = s.metadata ? Object.entries(s.metadata) : [];
    lines.push("      \"Backends\": " + (bits.length ? "{ " + bits.join(", ") + " }" : "{}") + (meta.length ? "," : ""));
    if (meta.length) lines.push("      \"Metadata\": { " + meta.map(([k, v]) => JSON.stringify(k) + ": " + JSON.stringify(String(v))).join(", ") + " }");
    lines.push("    }" + (i < services.length - 1 ? "," : ""));
  });
  lines.push("  }", "}");
  return lines.join("\n") + "\n";
}
const NAME_RE = /^[A-Za-z0-9._-]+$/, PATH_RE = /^(\/[^/{}*?#\s]+)+$/;
function isAddress(s) {
  try {
    const u = new URL(String(s));
    return (u.protocol === "http:" || u.protocol === "https:") && !!u.hostname;
  } catch (e) { return false; }
}
export function serviceProblems(service, otherNames = []) {
  const out = [], s = service || {}, name = s.name == null ? "" : String(s.name);
  if (name.trim() === "") out.push("Enter a name.");
  else if (!NAME_RE.test(name)) out.push("Use only letters, digits, '.', '_' and '-' in the name.");
  else {
    const lower = name.toLowerCase(), clash = (otherNames || []).find(o => String(o).toLowerCase() === lower);
    if (clash != null) out.push("There's already a service '" + clash + "'.");
  }
  const path = s.path == null ? "" : String(s.path);
  if (!PATH_RE.test(path)) out.push("Write the path like /shop/api, without a wildcard or a last /.");
  const dev = Array.isArray(s.dev) ? s.dev : [], qa = Array.isArray(s.qa) ? s.qa : [], all = [...dev, ...qa];
  if (all.length === 0) out.push("Enter at least one backend.");
  for (const a of all) if (!isAddress(a)) out.push("'" + a + "' isn't an address. Write it like https://orders-api-dev.example.com/.");
  return out;
}
export function diffLines(before, after) {
  const a = String(before == null ? "" : before).split(/\r?\n/), b = String(after == null ? "" : after).split(/\r?\n/);
  let start = 0; while (start < a.length && start < b.length && a[start] === b[start]) start++;
  let endA = a.length, endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) { endA--; endB--; }
  const out = [];
  for (let i = 0; i < start; i++) out.push({ kind: "same", text: a[i] });
  const midA = a.slice(start, endA), midB = b.slice(start, endB);
  if (midA.length * midB.length > 4000000) {
    for (const t of midA) out.push({ kind: "removed", text: t });
    for (const t of midB) out.push({ kind: "added", text: t });
  } else if (midA.length || midB.length) {
    const n = midA.length, m = midB.length, w = m + 1, dp = new Uint32Array((n + 1) * w);
    for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) {
      dp[i * w + j] = midA[i] === midB[j] ? dp[(i + 1) * w + j + 1] + 1 : Math.max(dp[(i + 1) * w + j], dp[i * w + j + 1]);
    }
    let i = 0, j = 0;
    while (i < n && j < m) {
      if (midA[i] === midB[j]) { out.push({ kind: "same", text: midA[i] }); i++; j++; }
      else if (dp[(i + 1) * w + j] >= dp[i * w + j + 1]) { out.push({ kind: "removed", text: midA[i] }); i++; }
      else { out.push({ kind: "added", text: midB[j] }); j++; }
    }
    while (i < n) out.push({ kind: "removed", text: midA[i++] });
    while (j < m) out.push({ kind: "added", text: midB[j++] });
  }
  for (let i = endA; i < a.length; i++) out.push({ kind: "same", text: a[i] });
  return out;
}
export function shortDiff(lines, context = 2) {
  const changed = []; for (let i = 0; i < lines.length; i++) if (lines[i].kind !== "same") changed.push(i);
  if (!changed.length) return [];
  const keep = new Set();
  for (const i of changed) for (let k = Math.max(0, i - context); k <= Math.min(lines.length - 1, i + context); k++) keep.add(k);
  const out = [];
  for (let i = 0; i < lines.length; i++) {
    if (keep.has(i)) out.push(lines[i]);
    else if (out.length && out[out.length - 1].kind === "gap") out[out.length - 1].count++;
    else if (i + 1 < lines.length && !keep.has(i + 1)) out.push({ kind: "gap", count: 1 });
    else out.push(lines[i]);
  }
  return out;
}
