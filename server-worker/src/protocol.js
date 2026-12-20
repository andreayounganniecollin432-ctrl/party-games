// 协议层：纯逻辑，不依赖 Workers 运行时，方便本地单测。
// 完全兼容现有 Plugin/Services/SyncClient.cs 的消息格式：
//   客户端 -> 服务器：{ type: "upsert", profile } / { type: "query", keys: [...] } / { type: "stats" } / { type: "delete", playerKey }
//   服务器 -> 客户端：{ type: "profile_update", profile, online } / { type: "profiles", items: [...] } / { type: "stats", online, profiles } / { type: "deleted", playerKey }

export const PROFILE_PREFIX = 'profile:';
export const MAX_PLAYER_KEY_LENGTH = 128;

// DO storage 单值上限 128KB（KV 风格）；Base64 贴纸最大 64KB，
// 加 JSON 包装后接近 90KB，留一点余量。
export const MAX_PROFILE_BYTES = 96 * 1024;

const encoder = new TextEncoder();

export function normalizeKey(profile) {
  const k = profile?.PlayerKey ?? profile?.playerKey;
  return typeof k === 'string' && k.trim() ? k.trim() : null;
}

/**
 * 处理一条客户端消息。
 * @param {string} raw 原始文本帧
 * @param {{get:Function, put:Function}} store DO storage
 * @param {(obj:any)=>void} reply 只发给发送者
 * @param {(obj:any)=>void} broadcast 发给所有连接（含发送者）
 * @param {(()=>number)|null} [getOnlineCount] 获取当前在线连接数（可选，保持 4 参数调用向后兼容）
 * @returns {Promise<{ok?:string, error?:string, key?:string, count?:number, online?:number, profiles?:number}>}
 */
export async function handleClientMessage(raw, store, reply, broadcast, getOnlineCount = null) {
  if (typeof raw !== 'string' || raw.length === 0) return { error: 'empty' };
  // 粗粒度上限，防止有人塞几 MB
  if (raw.length > MAX_PROFILE_BYTES * 2) return { error: 'too large' };

  let msg;
  try {
    msg = JSON.parse(raw);
  } catch {
    return { error: 'bad json' };
  }

  if (!msg || typeof msg !== 'object') return { error: 'bad message' };

  switch (msg.type) {
    case 'upsert': {
      const profile = msg.profile;
      if (!profile || typeof profile !== 'object') return { error: 'missing profile' };

      const key = normalizeKey(profile);
      if (!key) return { error: 'missing PlayerKey' };

      const text = JSON.stringify(profile);
      if (encoder.encode(text).length > MAX_PROFILE_BYTES) {
        return { error: 'profile too large' };
      }

      await store.put(PROFILE_PREFIX + key, text);
      broadcast({ type: 'profile_update', profile });
      return { ok: 'upsert', key };
    }

    case 'query': {
      const keys = Array.isArray(msg.keys) ? msg.keys : [];
      const items = [];

      for (const k of keys) {
        if (typeof k !== 'string') continue;
        const key = k.trim();
        if (!key) continue;

        const text = await store.get(PROFILE_PREFIX + key);
        if (typeof text !== 'string') continue;

        try {
          items.push(JSON.parse(text));
        } catch {
          // 存进去的一定是合法 JSON，这里只防御手工写坏的数据
        }
      }

      reply({ type: 'profiles', items });
      return { ok: 'query', count: items.length };
    }

    case 'stats': {
      const online = typeof getOnlineCount === 'function' ? Number(getOnlineCount()) || 0 : 0;
      let profiles = 0;
      if (typeof store?.list === 'function') {
        const stored = await store.list({ prefix: PROFILE_PREFIX });
        profiles = stored?.size ?? 0;
      }
      reply({ type: 'stats', online, profiles });
      return { ok: 'stats', online, profiles };
    }

    case 'delete': {
      const key = normalizeKey(msg);
      if (!key) {
        reply({ type: 'error', message: 'missing playerKey' });
        return { error: 'missing playerKey' };
      }
      if (key.length > MAX_PLAYER_KEY_LENGTH) {
        reply({ type: 'error', message: 'playerKey too large' });
        return { error: 'playerKey too large' };
      }
      // 安全边界：严格只允许删除 PROFILE_PREFIX ('profile:') 下的键，禁止触碰存储中其他前缀
      await store.delete(PROFILE_PREFIX + key);
      reply({ type: 'deleted', playerKey: key });
      return { ok: 'delete', key };
    }

    default:
      return { error: 'unknown type' };
  }
}

/**
 * 从旧的 ASP.NET 服务器导出的 profiles.json 迁移。
 * 旧格式：{ "名字@服务器": { ...profile }, ... }
 */
export async function importLegacy(json, store) {
  const map = typeof json === 'string' ? JSON.parse(json) : json;
  if (!map || typeof map !== 'object') throw new Error('bad legacy file');

  let count = 0;
  for (const [key, profile] of Object.entries(map)) {
    const text = JSON.stringify(profile);
    if (encoder.encode(text).length > MAX_PROFILE_BYTES) continue;
    await store.put(PROFILE_PREFIX + key, text);
    count++;
  }
  return count;
}
