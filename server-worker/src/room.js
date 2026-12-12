import { handleClientMessage, importLegacy, PROFILE_PREFIX } from './protocol.js';

/**
 * 全局唯一的同步房间。
 *
 * 用 Durable Object 的原因：Worker 实例是无状态的，每个请求独立，
 * 拿不到「当前所有在线连接」。而现有协议需要 upsert 后向所有在线客户端广播，
 * 所以必须有一个单实例持有连接集合 —— 这就是 DO。
 *
 * 连接用 Hibernation API（ctx.acceptWebSocket），这样房间空闲时 DO 可以休眠，
 * 不持续消耗 duration，免费额度才扛得住。
 */
export class SyncRoom {
  constructor(ctx, env) {
    this.ctx = ctx;
    this.env = env;
  }

  async fetch(request) {
    const url = new URL(request.url);

    if (url.pathname === '/stats') {
      const stored = await this.ctx.storage.list({ prefix: PROFILE_PREFIX });
      return Response.json({
        service: 'NameplateSync',
        online: this.liveSockets().length,
        profiles: stored.size,
        now: new Date().toISOString(),
      });
    }

    if (url.pathname === '/import' && request.method === 'POST') {
      return this.handleImport(request);
    }

    if ((request.headers.get('Upgrade') || '').toLowerCase() !== 'websocket') {
      return new Response('expected websocket upgrade', { status: 426 });
    }

    const pair = new WebSocketPair();
    const client = pair[0];
    const server = pair[1];

    this.ctx.acceptWebSocket(server);

    // 连接建立后主动推一次在线与配置统计，客户端连上即知人数，无需额外 HTTP 请求
    let profiles = 0;
    try {
      const stored = await this.ctx.storage.list({ prefix: PROFILE_PREFIX });
      profiles = stored.size;
    } catch {
      /* ignore */
    }
    this.safeSend(server, {
      type: 'stats',
      online: Math.max(1, this.liveSockets().length),
      profiles,
    });

    return new Response(null, { status: 101, webSocket: client });
  }

  async handleImport(request) {
    const expected = this.env.IMPORT_TOKEN;
    if (!expected) {
      return new Response('import disabled (IMPORT_TOKEN not set)', { status: 403 });
    }

    const provided = request.headers.get('X-Import-Token') || '';
    if (provided !== expected) {
      return new Response('forbidden', { status: 403 });
    }

    let body;
    try {
      body = await request.text();
    } catch {
      return new Response('bad body', { status: 400 });
    }

    try {
      const count = await importLegacy(body, this.ctx.storage);
      return Response.json({ imported: count });
    } catch (e) {
      return new Response('import failed: ' + e.message, { status: 400 });
    }
  }

  // ---- Hibernation 回调 ----

  async webSocketMessage(ws, message) {
    const raw = typeof message === 'string'
      ? message
      : new TextDecoder().decode(message);

    try {
      await handleClientMessage(
        raw,
        this.ctx.storage,
        (obj) => this.safeSend(ws, obj),
        (obj) => this.broadcast(obj),
        () => this.liveSockets().length,
      );
    } catch (e) {
      // 单条消息出错不能拖垮整个房间
      this.safeSend(ws, { type: 'error', message: String(e?.message ?? e) });
    }
  }

  async webSocketClose(ws, code, reason) {
    try {
      ws.close(code === 1005 ? 1000 : code, reason || 'closed');
    } catch {
      /* 已经关了 */
    }
  }

  async webSocketError(ws, error) {
    console.warn('websocket error', error);
    try {
      ws.close(1011, 'error');
    } catch {
      /* ignore */
    }
  }

  // ---- 工具 ----

  liveSockets() {
    return this.ctx.getWebSockets().filter((ws) => ws.readyState === 1);
  }

  broadcast(obj) {
    const sockets = this.liveSockets();
    const data = JSON.stringify({ ...obj, online: sockets.length });
    for (const ws of sockets) {
      try {
        ws.send(data);
      } catch {
        /* 单个连接发失败不影响别人 */
      }
    }
  }

  safeSend(ws, obj) {
    try {
      if (ws.readyState === 1) ws.send(JSON.stringify(obj));
    } catch {
      /* ignore */
    }
  }
}
