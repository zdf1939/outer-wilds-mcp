import test from "node:test";
import assert from "node:assert/strict";
import { createHash, webcrypto } from "node:crypto";
import { readFileSync } from "node:fs";
import vm from "node:vm";

const html = readFileSync(new URL("../player.html", import.meta.url), "utf8");
const script = html.split("<script>")[1].split("</script>")[0];
const source = process.env.OW_TEST_MP4 ? readFileSync(process.env.OW_TEST_MP4) : Buffer.alloc(804321, 27);
const block = 384 * 1024;
const take = {
  status: "ready", recording_id: "b".repeat(32), fps: 10, frames: 120,
  size_bytes: source.length, parts: Math.ceil(source.length / block),
  sha256: createHash("sha256").update(source).digest("hex"),
};

async function run(corrupt) {
  const elements = new Map();
  const document = {
    querySelector(key) {
      if (!elements.has(key)) elements.set(key, {
        removeAttribute(k) { delete this[k]; }, async play() {},
      });
      return elements.get(key);
    },
  };
  const events = {};
  let file, requests = 0;
  const URL = { createObjectURL(blob) { file = blob; return "blob:test"; }, revokeObjectURL() {} };
  const notify = data => events.message({source: window.parent, data:{jsonrpc:"2.0", ...data}});
  const window = {
    addEventListener(name, cb) { events[name] = cb; },
    parent: {
      postMessage({method, params, id}) {
        if (method === "ui/initialize") return notify({id, result:{}});
        if (method === "ui/notifications/initialized")
          return notify({method:"ui/notifications/tool-result", params:{structuredContent:take}});
        assert.equal(method, "tools/call");
        assert.equal(params.name, "read_recording");
        const part = params.arguments.part;
        assert.equal(params.arguments.recording_id, take.recording_id);
        assert.equal(part, requests++);
        const data = Buffer.from(source.subarray(part * block, (part+1) * block));
        if (corrupt && part === 1) data[0] ^= 1;
        notify({id, result:{
          structuredContent: {...take, part},
          content:[{type:"text",text:"{}"},{type:"resource",resource:{blob:data.toString("base64")}}],
        }});
      },
    },
  };
  vm.runInNewContext(script, {window, document, URL, crypto:webcrypto, atob, Blob, setTimeout, clearTimeout});
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(requests, 0);
  const button = document.querySelector("button");
  assert.equal(button.hidden, false);
  await button.onclick();
  assert.equal(requests, take.parts);
  if (corrupt) {
    assert.equal(file, undefined);
    assert.equal(button.disabled, false);
    assert.equal(document.querySelector("a").hidden, true);
  } else {
    assert.equal(file.type, "video/mp4");
    assert.deepEqual(Buffer.from(await file.arrayBuffer()), source);
    assert.equal(document.querySelector("a").href, "blob:test");
    assert.equal(document.querySelector("video").src, "blob:test");
  }
}

test("player loads only on click and assembles all verified parts", () => run(false));
test("player rejects a changed byte and allows retry", () => run(true));
