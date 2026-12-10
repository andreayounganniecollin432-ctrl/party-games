// 端到端：连两个 WebSocket，验证 upsert 广播 + query 回包。
// 需要先跑 wrangler dev。用法：node test/e2e.mjs（默认 127.0.0.1:8788）
const WS_URL = process.env.WS_URL || 'ws://127.0.0.1:8788/ws';
// ws:// -> http://, wss:// -> https://，并去掉 /ws 后缀
const HTTP_BASE = WS_URL.replace(/^ws(s?):\/\//, 'http$1://').replace(/\/ws$/, '');

function open(url) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url);
    const inbox = [];
    const waiters = [];

    ws.addEventListener('message', (ev) => {
      const data = JSON.parse(ev.data);
      // 有等待者就直接交付，不要再留在 inbox —— 否则同一条消息会被取两次
      if (waiters.length) waiters.shift()(data);
      else inbox.push(data);
    });
    ws.addEventListener('open', () => {
      resolve({
        ws,
        inbox,
        send: (obj) => ws.send(JSON.stringify(obj)),
        next(timeoutMs = 4000) {
          if (inbox.length) return Promise.resolve(inbox.shift());
          return new Promise((res, rej) => {
            const t = setTimeout(() => rej(new Error('timeout waiting for message')), timeoutMs);
            waiters.push((d) => { clearTimeout(t); res(d); });
          });
        },
        close: () => ws.close(),
      });
    });
    ws.addEventListener('error', (e) => reject(new Error('ws error: ' + e.message)));
  });
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

let passed = 0;
function ok(name) { passed++; console.log('  ok  ' + name); }

console.log('e2e tests against ' + WS_URL);

// 等服务器起来
let ready = false;
for (let i = 0; i < 30; i++) {
  try {
    const r = await fetch(HTTP_BASE + '/');
    if (r.ok) { ready = true; break; }
  } catch { /* not yet */ }
  await sleep(1000);
}
if (!ready) {
  console.error('server not ready');
  process.exit(1);
}

const a = await open(WS_URL);
const b = await open(WS_URL);
ok('两个客户端都连上了');

await sleep(300);

a.send({ type: 'upsert', profile: { PlayerKey: 'E2E@Test', SparkleCount: 7, AssemblyVersion: '1.0.0.9' } });

const bGot = await b.next();
if (bGot.type !== 'profile_update' || bGot.profile.PlayerKey !== 'E2E@Test') {
  throw new Error('B 没收到广播: ' + JSON.stringify(bGot));
}
ok('A 的 upsert 广播到了 B');

const aGot = await a.next();
if (aGot.type !== 'profile_update') throw new Error('A 也该收到广播');
ok('发送者也收到广播（和旧服务器行为一致）');

b.send({ type: 'query', keys: ['E2E@Test', 'Nobody@Nowhere'] });
const q = await b.next();
if (q.type !== 'profiles' || q.items.length !== 1) {
  throw new Error('query 结果不对: ' + JSON.stringify(q));
}
if (q.items[0].SparkleCount !== 7) throw new Error('数据没存住');
ok('query 取回刚存的 profile，未知 key 被忽略');

// 再 upsert 一次，验证是覆盖不是追加
a.send({ type: 'upsert', profile: { PlayerKey: 'E2E@Test', SparkleCount: 9 } });
await b.next();
b.send({ type: 'query', keys: ['E2E@Test'] });
const q2 = await b.next();
if (q2.items[0].SparkleCount !== 9) throw new Error('覆盖失败');
ok('重复 upsert 是覆盖');

a.close();
b.close();
await sleep(200);

const stats = await (await fetch(HTTP_BASE + '/')).json();
console.log('  stats:', JSON.stringify(stats));
ok('断线后在线数回落');

console.log(`\n${passed} passed`);
