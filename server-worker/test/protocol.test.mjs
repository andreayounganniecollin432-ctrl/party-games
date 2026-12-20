// 直接 node test/protocol.test.mjs 就能跑，不需要 wrangler。
// 验证的是「和现有 ASP.NET 服务器完全一致的协议行为」。
import assert from 'node:assert/strict';
import {
  handleClientMessage,
  importLegacy,
  normalizeKey,
  PROFILE_PREFIX,
  MAX_PROFILE_BYTES,
} from '../src/protocol.js';

function mockStore(initial = {}) {
  const map = new Map(Object.entries(initial));
  return {
    map,
    async get(k) { return map.get(k) ?? null; },
    async put(k, v) { map.set(k, v); },
    async delete(k) { return map.delete(k); },
    async list({ prefix = '' } = {}) {
      const out = new Map();
      for (const [k, v] of map) if (k.startsWith(prefix)) out.set(k, v);
      return out;
    },
  };
}

function recorder() {
  const sent = [];
  return { sent, push: (o) => sent.push(o) };
}

let passed = 0;
async function test(name, fn) {
  await fn();
  passed++;
  console.log('  ok  ' + name);
}

console.log('protocol tests');

await test('upsert 写入存储并广播给所有人', async () => {
  const store = mockStore();
  const out = recorder();
  const broadcast = recorder();
  const r = await handleClientMessage(
    JSON.stringify({ type: 'upsert', profile: { PlayerKey: 'A@B', AssemblyVersion: '1' } }),
    store, out.push, broadcast.push,
  );

  assert.equal(r.ok, 'upsert');
  assert.equal(r.key, 'A@B');
  assert.ok(store.map.has(PROFILE_PREFIX + 'A@B'));
  assert.equal(broadcast.sent.length, 1);
  assert.equal(broadcast.sent[0].type, 'profile_update');
  assert.equal(broadcast.sent[0].profile.PlayerKey, 'A@B');
  assert.equal(out.sent.length, 0, 'upsert 不单独回包');
});

await test('query 只回给发送者，且能取回 upsert 的数据', async () => {
  const store = mockStore();
  const out = recorder();
  const broadcast = recorder();

  await handleClientMessage(
    JSON.stringify({ type: 'upsert', profile: { PlayerKey: 'A@B', SparkleCount: 12 } }),
    store, out.push, broadcast.push,
  );

  const r = await handleClientMessage(
    JSON.stringify({ type: 'query', keys: ['A@B', 'missing@B'] }),
    store, out.push, broadcast.push,
  );

  assert.equal(r.ok, 'query');
  assert.equal(r.count, 1);
  assert.equal(out.sent.length, 1);
  assert.equal(out.sent[0].type, 'profiles');
  assert.equal(out.sent[0].items.length, 1);
  assert.equal(out.sent[0].items[0].SparkleCount, 12);
  assert.equal(broadcast.sent.length, 1, 'query 不广播');
});

await test('坏 JSON 不会抛异常', async () => {
  const r = await handleClientMessage('{not json', mockStore(), () => {}, () => {});
  assert.equal(r.error, 'bad json');
});

await test('缺 PlayerKey 被拒绝', async () => {
  const r = await handleClientMessage(
    JSON.stringify({ type: 'upsert', profile: { SparkleCount: 4 } }),
    mockStore(), () => {}, () => {},
  );
  assert.equal(r.error, 'missing PlayerKey');
});

await test('小写 playerKey 也认', async () => {
  const r = await handleClientMessage(
    JSON.stringify({ type: 'upsert', profile: { playerKey: 'C@D' } }),
    mockStore(), () => {}, () => {},
  );
  assert.equal(r.ok, 'upsert');
  assert.equal(r.key, 'C@D');
});

await test('超大 profile 被拒绝而不是写坏存储', async () => {
  const big = 'x'.repeat(MAX_PROFILE_BYTES + 100);
  const r = await handleClientMessage(
    JSON.stringify({ type: 'upsert', profile: { PlayerKey: 'E@F', CustomStickerBase64: big } }),
    mockStore(), () => {}, () => {},
  );
  assert.equal(r.error, 'profile too large');
});

await test('未知 type 不崩', async () => {
  const r = await handleClientMessage(
    JSON.stringify({ type: 'ping' }), mockStore(), () => {}, () => {},
  );
  assert.equal(r.error, 'unknown type');
});

await test('query 的 keys 不是数组也不崩', async () => {
  const out = recorder();
  const r = await handleClientMessage(
    JSON.stringify({ type: 'query', keys: 'A@B' }), mockStore(), out.push, () => {},
  );
  assert.equal(r.ok, 'query');
  assert.deepEqual(out.sent[0].items, []);
});

await test('normalizeKey 去掉首尾空格', async () => {
  assert.equal(normalizeKey({ PlayerKey: '  A@B  ' }), 'A@B');
  assert.equal(normalizeKey({}), null);
  assert.equal(normalizeKey(null), null);
});

await test('旧 profiles.json 能整包导入', async () => {
  const store = mockStore();
  const legacy = {
    'A@B': { PlayerKey: 'A@B', FlowMode: 2 },
    'C@D': { PlayerKey: 'C@D', FlowMode: 0 },
  };
  const n = await importLegacy(JSON.stringify(legacy), store);
  assert.equal(n, 2);
  assert.ok(store.map.has(PROFILE_PREFIX + 'A@B'));
  assert.ok(store.map.has(PROFILE_PREFIX + 'C@D'));
});

await test('delete 只删 profile: 前缀并回 deleted，不广播也不动其他前缀', async () => {
  const store = mockStore({
    [PROFILE_PREFIX + 'Victim@World']: JSON.stringify({ PlayerKey: 'Victim@World' }),
    'meta:keep': '1',
  });
  const out = recorder();
  const broadcast = recorder();

  const r = await handleClientMessage(
    JSON.stringify({ type: 'delete', playerKey: '  Victim@World  ' }),
    store, out.push, broadcast.push,
  );

  assert.equal(r.ok, 'delete');
  assert.equal(r.key, 'Victim@World');
  assert.equal(store.map.has(PROFILE_PREFIX + 'Victim@World'), false);
  assert.equal(store.map.get('meta:keep'), '1', '非 profile: 前缀不能被删');
  assert.equal(out.sent.length, 1);
  assert.deepEqual(out.sent[0], { type: 'deleted', playerKey: 'Victim@World' });
  assert.equal(broadcast.sent.length, 0, 'delete 不广播');
});

await test('delete 缺 playerKey 或超长会被拒绝并返回 error', async () => {
  const store = mockStore();
  const out = recorder();

  const r1 = await handleClientMessage(
    JSON.stringify({ type: 'delete', playerKey: '   ' }),
    store, out.push, () => {},
  );
  assert.equal(r1.error, 'missing playerKey');
  assert.equal(out.sent[0].type, 'error');

  const r2 = await handleClientMessage(
    JSON.stringify({ type: 'delete', playerKey: 'x'.repeat(129) }),
    store, out.push, () => {},
  );
  assert.equal(r2.error, 'playerKey too large');
  assert.equal(out.sent[1].type, 'error');
});

console.log(`\n${passed} passed`);
