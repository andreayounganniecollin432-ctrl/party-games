import { SyncRoom } from './room.js';

// Durable Object 必须从入口模块导出，wrangler 才能注册它
export { SyncRoom };

const ROOM_NAME = 'global';

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    // 所有连接都进同一个房间（和原来那个单进程 ASP.NET 服务器的语义一致）
    const stub = env.SYNC_ROOM.get(env.SYNC_ROOM.idFromName(ROOM_NAME));

    if (url.pathname === '/ws') {
      return stub.fetch(request);
    }

    if (url.pathname === '/' ) {
      return stub.fetch(new Request('https://do.internal/stats'));
    }

    if (url.pathname === '/import') {
      return stub.fetch(request);
    }

    return new Response(
      'NameplateSync worker\n\n' +
      '  /ws       WebSocket（插件连接用）\n' +
      '  /        状态\n' +
      '  /import  导入旧 profiles.json（POST，需 X-Import-Token）\n',
      { status: 404, headers: { 'content-type': 'text/plain; charset=utf-8' } },
    );
  },
};
