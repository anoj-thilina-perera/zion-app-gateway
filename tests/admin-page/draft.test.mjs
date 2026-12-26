import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const source = readFileSync(new URL("../../src/Zion.AppGateway/Admin/draft.js", import.meta.url));
const draft = await import("data:text/javascript;base64," + source.toString("base64"));
const realText = readFileSync(new URL("../../src/Zion.AppGateway/services.json", import.meta.url), "utf8");
const { parseJsonc, hasComments, readServices, writeServices, serviceProblems, diffLines, shortDiff } = draft;

test("exports exactly the draft functions", () => {
  assert.deepEqual(Object.keys(draft).sort(), ["diffLines", "hasComments", "parseJsonc", "readServices", "serviceProblems", "shortDiff", "writeServices"]);
});

test("parseJsonc: comments, trailing commas, texts and line numbers", () => {
  const text = `// head\n{\n  /* block\n  comment */\n  "url": "https://a/,]",\n  "a": [1, 2,],\n  "b": { "c": true, },\n}\n`;
  assert.deepEqual(parseJsonc(text), { url: "https://a/,]", a: [1, 2], b: { c: true } });
  let e1; try { parseJsonc(`{\n  "a": 1\n  "b": 2\n}`); } catch (e) { e1 = e; }
  assert.match(e1.message, /^line 3: /);
  let e2; try { parseJsonc(`{\n  // c\n  "a" 1\n}`); } catch (e) { e2 = e; }
  assert.match(e2.message, /^line 3: /);
  let e3; try { parseJsonc(`{"a":}`); } catch (e) { e3 = e; }
  let raw; try { JSON.parse(`{"a":}`); } catch (e) { raw = e.message; }
  assert.equal(e3 instanceof Error, true);
  assert.equal(e3.message, raw);
});

test("hasComments: only comments outside texts, never throws", () => {
  assert.equal(hasComments(`{"a": 1}`), false);
  assert.equal(hasComments(`{"url": "https://a/,]", "p": "/* not a comment */"}`), false);
  assert.equal(hasComments(`{\n  // yes\n  "a": 1\n}`), true);
  assert.equal(hasComments(`/* yes */ {}`), true);
  assert.equal(hasComments(`{"a": "// x"} // tail`), true);
  for (const v of [null, undefined, 42, "{", `"open //`, "{ /*"]) assert.doesNotThrow(() => hasComments(v));
  assert.equal(hasComments(realText), false);
});

test("readServices: blank input gives no services", () => {
  assert.deepEqual(readServices(null), []);
  assert.deepEqual(readServices(undefined), []);
  assert.deepEqual(readServices("   \n\t"), []);
  assert.deepEqual(readServices("{ /* nothing yet */ }"), []);
});

test("readServices: member names ignore case, addresses and metadata become texts", () => {
  const text = `{\n  // c\n  "SERVICES": {\n    "a": {\n      "PATH": "/a",\n      "backends": { "DEV": "https://a/", "Qa": ["https://q1/", "https://q2/"] },\n      "METADATA": { "Flag": true, "N": 60 }\n    }\n  }\n}`;
  assert.deepEqual(readServices(text), [{ name: "a", path: "/a", dev: ["https://a/"], qa: ["https://q1/", "https://q2/"], metadata: { Flag: "true", N: "60" } }]);
});

test("readServices: unknown members and backends are refused", () => {
  const base = `{"Services":{"shop":{"Path":"/s","Backends":{"dev":"https://a/"}`;
  assert.throws(() => readServices(base + `,"Mock":"yes"}}}`), { message: "Service 'shop' has a setting 'Mock' that this form doesn't know. Edit the file instead." });
  assert.throws(() => readServices(`{"Services":{"shop":{"Path":"/s","Backends":{"dev":"https://a/","prod":"https://a/"}}}}`), { message: "Service 'shop' has backends for 'prod' that this form doesn't know. Edit the file instead." });
  assert.throws(() => readServices('{"Services": {}, "Mocks": {}}'), { message: "The file has a section 'Mocks' that this form doesn't know. Edit the file instead." });
  assert.throws(() => readServices(`{"Services": []}`), e => /Services/.test(e.message) && /object/.test(e.message));
  assert.throws(() => readServices(`{"Services": {"a": "x"}}`), e => /Service 'a'/.test(e.message) && /object/.test(e.message));
  assert.throws(() => readServices(`[1]`), e => /object/.test(e.message));
});

test("readServices and writeServices keep __proto__ and constructor", () => {
  const text = `{"Services":{"__proto__":{"Path":"/p","Backends":{"dev":"https://p/"},"Metadata":{"__proto__":"v","constructor":"c","Normal":"n"}},"constructor":{"Path":"/c","Backends":{"dev":["https://c1/","https://c2/"]}}}}`;
  const list = readServices(text);
  const protoMeta = Object.fromEntries([["__proto__", "v"], ["constructor", "c"], ["Normal", "n"]]);
  assert.deepEqual(list, [{ name: "__proto__", path: "/p", dev: ["https://p/"], qa: [], metadata: protoMeta }, { name: "constructor", path: "/c", dev: ["https://c1/", "https://c2/"], qa: [], metadata: {} }]);
  assert.equal(Object.getPrototypeOf(list[0].metadata), Object.prototype);
  assert.equal(Object.prototype.v, undefined);
  assert.deepEqual(Object.entries(list[0].metadata), [["__proto__", "v"], ["constructor", "c"], ["Normal", "n"]]);
  const out = writeServices(list);
  assert.match(out, /"__proto__": \{/);
  assert.match(out, /"constructor": \{/);
  assert.match(out, /"__proto__": "v"/);
  assert.deepEqual(readServices(out), list);
  assert.equal(Object.hasOwn(JSON.parse(out).Services, "__proto__"), true);
});

test("services.json round trip is byte for byte and keeps file order", () => {
  const list = readServices(realText);
  assert.deepEqual(list.map(s => s.name), ["shop-app", "shop-api", "billing-app", "billing-api"]);
  assert.deepEqual(list[0].metadata, { RedirectBarePath: "true" });
  assert.deepEqual(list[1].qa, ["https://shop-api-qa.example.com/"]);
  assert.deepEqual(list[1].metadata, {});
  assert.deepEqual(list[2].dev, ["https://billing-app-dev.example.com/"]);
  assert.equal(writeServices(list), realText);
});

test("writeServices: layout, several addresses, empty members, no services", () => {
  assert.equal(writeServices([]), "{\n  \"Services\": {}\n}\n");
  const services = [
    { name: "a", path: "/a", dev: [], qa: ["https://a/", "https://b/"], metadata: {} },
    { name: "b", path: "/b", dev: ["https://b/"], qa: [], metadata: { K: "v", X: "1" } }
  ];
  const text = writeServices(services);
  assert.equal(text, `{\n  "Services": {\n    "a": {\n      "Path":     "/a",\n      "Backends": { "qa": [ "https://a/", "https://b/" ] }\n    },\n    "b": {\n      "Path":     "/b",\n      "Backends": { "dev": "https://b/" },\n      "Metadata": { "K": "v", "X": "1" }\n    }\n  }\n}\n`);
  assert.deepEqual(readServices(text), services);
});

test("serviceProblems: each sentence", () => {
  const good = { name: "shop.api-1_x", path: "/shop/api", dev: ["https://a/"], qa: [], metadata: {} };
  assert.deepEqual(serviceProblems(good, ["other"]), []);
  assert.deepEqual(serviceProblems({ ...good, name: "" }, []), ["Enter a name."]);
  assert.deepEqual(serviceProblems({ ...good, name: "a b" }, []), ["Use only letters, digits, '.', '_' and '-' in the name."]);
  assert.deepEqual(serviceProblems({ ...good, name: "Shop.Api" }, ["shop.api"]), ["There's already a service 'shop.api'."]);
  assert.deepEqual(serviceProblems({ ...good, path: "/shop/*" }, []), ["Write the path like /shop/api, without a wildcard or a last /."]);
  assert.deepEqual(serviceProblems({ ...good, path: "/shop/" }, []), ["Write the path like /shop/api, without a wildcard or a last /."]);
  assert.deepEqual(serviceProblems({ ...good, dev: [], qa: [] }, []), ["Enter at least one backend."]);
  assert.deepEqual(serviceProblems({ ...good, qa: ["http://", "ftp://x/"] }, []), ["'http://' isn't an address. Write it like https://orders-api-dev.example.com/.", "'ftp://x/' isn't an address. Write it like https://orders-api-dev.example.com/."]);
  assert.deepEqual(serviceProblems({ ...good, dev: ["https://a/", "/rel"] }, []), ["'/rel' isn't an address. Write it like https://orders-api-dev.example.com/."]);
});

test("diffLines: same, removed before added, line endings", () => {
  assert.deepEqual(diffLines("a\nb\nc", "a\nx\nc"), [{ kind: "same", text: "a" }, { kind: "removed", text: "b" }, { kind: "added", text: "x" }, { kind: "same", text: "c" }]);
  assert.deepEqual(diffLines("a\r\nb", "a\r\nb"), [{ kind: "same", text: "a" }, { kind: "same", text: "b" }]);
  assert.deepEqual(diffLines("a\nb", "a\nb\nc"), [{ kind: "same", text: "a" }, { kind: "same", text: "b" }, { kind: "added", text: "c" }]);
  assert.deepEqual(diffLines("a\nb\nc", "a\nc"), [{ kind: "same", text: "a" }, { kind: "removed", text: "b" }, { kind: "same", text: "c" }]);
  assert.deepEqual(diffLines("x\ny", "y\nz"), [{ kind: "removed", text: "x" }, { kind: "same", text: "y" }, { kind: "added", text: "z" }]);
});

test("diffLines: random tests apply back to before and after", () => {
  let seed = 12345;
  const rnd = n => (seed = (seed * 1664525 + 1013904223) >>> 0) % n;
  const pool = ["a", "b", "c", "", "x y", "z"];
  const make = () => Array.from({ length: rnd(9) }, () => pool[rnd(pool.length)]).join("\n");
  for (let t = 0; t < 150; t++) {
    const before = make(), after = rnd(3) === 0 ? before : make();
    const diff = diffLines(before, after);
    const join = kinds => diff.filter(d => kinds.includes(d.kind)).map(d => d.text).join("\n");
    assert.equal(join(["same", "removed"]), before);
    assert.equal(join(["same", "added"]), after);
  }
});

test("diffLines: more than 4 million pairs falls back to remove then add", () => {
  const before = Array.from({ length: 2001 }, (_, i) => "a" + i).join("\n");
  const after = Array.from({ length: 2001 }, (_, i) => "b" + i).join("\n");
  const diff = diffLines(before, after);
  assert.equal(diff.length, 4002);
  assert.equal(diff[0].kind, "removed");
  assert.equal(diff[2000].kind, "removed");
  assert.equal(diff[2001].kind, "added");
  assert.equal(diff[diff.length - 1].kind, "added");
});

test("shortDiff: unchanged gives [], context keeps nearby same lines, rest is gap", () => {
  assert.deepEqual(shortDiff(diffLines("a\nb", "a\nb")), []);
  const lines = diffLines("0\n1\n2\n3\n4\n5\n6\n7\n8\n9", "0\n1\n2\n3\nX\n5\n6\n7\n8\n9");
  assert.deepEqual(shortDiff(lines, 1), [{ kind: "gap", count: 3 }, { kind: "same", text: "3" }, { kind: "removed", text: "4" }, { kind: "added", text: "X" }, { kind: "same", text: "5" }, { kind: "gap", count: 4 }]);
  const two = shortDiff(lines);
  assert.deepEqual(two[0], { kind: "gap", count: 2 });
  assert.equal(two[1].kind, "same");
  assert.equal(two[1].text, "2");
  assert.equal(two[two.length - 1].kind, "gap");
  assert.equal(two[two.length - 1].count, 3);
});

test("shortDiff: a single equal line is shown, not counted", () => {
  const texts = (before, after) => shortDiff(diffLines(before, after), 1).map(l => l.kind === "gap" ? l.count : l.text);
  assert.deepEqual(texts("a\nb\nc\nd\n", "a\nB\nc\nd\n"), ["a", "b", "B", "c", 2]);
  assert.deepEqual(texts("a\nb\nc\nd", "a\nB\nc\nd"), ["a", "b", "B", "c", "d"]);
  assert.deepEqual(texts("a\nb\nc", "a\nb\nC"), ["a", "b", "c", "C"]);
});
