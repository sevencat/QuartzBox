import type { ProblemDetails } from './types'

/**
 * API 基址。页面挂在 `{prefix}/`，所以 `api/` 相对路径天然解析为 `{prefix}/api/`，
 * 部署到任意子路径都不需要额外配置。
 */
const apiBase = new URL('api/', window.location.href).toString()

/** 写操作必须携带的请求头：与后端 `QuartzBoxApiConventions.RequestHeader` 一致，用于防 CSRF。 */
export const CSRF_HEADER = 'X-QuartzBox-Request'

/** API 调用失败。保留状态码与后端返回的 detail，便于界面直接展示。 */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
  ) {
    super(message)
    this.name = 'ApiError'
  }
}

async function request<T>(method: string, path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  const headers: Record<string, string> = { Accept: 'application/json' }

  if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
  }

  if (method !== 'GET') {
    headers[CSRF_HEADER] = '1'
  }

  const response = await fetch(apiBase + path.replace(/^\//, ''), {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    signal,
    credentials: 'same-origin',
  })

  if (!response.ok) {
    let detail = `${response.status} ${response.statusText}`

    try {
      const problem = (await response.json()) as ProblemDetails
      if (problem.detail) {
        detail = problem.detail
      } else if (problem.title) {
        detail = problem.title
      }
    } catch {
      // 非 JSON 响应（例如 401 的 HTML 表单）就用状态码兜底。
    }

    throw new ApiError(response.status, detail)
  }

  if (response.status === 204) {
    return undefined as T
  }

  return (await response.json()) as T
}

/** 构造查询串，忽略空值。 */
export function query(params: Record<string, string | number | boolean | undefined | null>): string {
  const search = new URLSearchParams()

  for (const [key, value] of Object.entries(params)) {
    if (value === undefined || value === null || value === '') {
      continue
    }

    search.set(key, String(value))
  }

  const text = search.toString()
  return text.length === 0 ? '' : `?${text}`
}

/**
 * 实时流（SSE）的绝对 URL。
 *
 * `EventSource` 不接受相对路径，必须给完整地址；这里复用 `apiBase` 的解析方式，
 * 因此部署到任意子路径都不用改。
 */
export function streamUrl(path: string): string {
  return apiBase + path.replace(/^\//, '')
}

export const api = {
  get: <T>(path: string, signal?: AbortSignal) => request<T>('GET', path, undefined, signal),
  post: <T>(path: string, body?: unknown) => request<T>('POST', path, body ?? {}),
  put: <T>(path: string, body?: unknown) => request<T>('PUT', path, body ?? {}),
  delete: <T>(path: string) => request<T>('DELETE', path),
}
