/**
 * HTTP login client for the account handshake.
 *
 * Flow: POST /auth/login with username + password returns a short-lived, single-use WebSocket ticket plus the
 * characters that account owns. The ticket is then sent in the WebSocket AuthenticateRequest together with the chosen
 * character id; the server consumes it atomically. The old client-chosen network id (sent from localStorage) is no
 * longer used anywhere.
 */

export interface AuthCharacter {
    characterId: string;
    name: string;
}

export interface LoginSession {
    ticket: string;
    expiresAtUtc: string;
    accountId: number;
    username: string;
    role: string;
    characters: AuthCharacter[];
}

interface ErrorBody {
    error?: string;
    message?: string;
}

const AUTH_REQUEST_TIMEOUT_MS = 15000;

function authBaseUrl(host: string, port: number): string {
    return `http://${host}:${port}`;
}

async function postJson<T>(url: string, body: unknown): Promise<T> {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), AUTH_REQUEST_TIMEOUT_MS);
    try {
        let response: Response;
        try {
            response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(body),
                signal: controller.signal,
            });
        } catch (error) {
            throw new Error(`Could not reach the server at ${url}.`);
        }

        let payload: unknown = undefined;
        try {
            payload = await response.json();
        } catch {
            payload = undefined;
        }

        if (!response.ok) {
            const message = (payload as ErrorBody | undefined)?.message;
            throw new Error(message && message.length > 0 ? message : `Request failed (${response.status}).`);
        }

        return payload as T;
    } finally {
        clearTimeout(timer);
    }
}

/** Verifies the account credentials and returns a one-time WebSocket ticket with the account's characters. */
export async function loginWithTicket(host: string, port: number, username: string, password: string): Promise<LoginSession> {
    const session = await postJson<LoginSession>(`${authBaseUrl(host, port)}/auth/login`, { username, password });
    if (!session || typeof session.ticket !== 'string' || session.ticket.length === 0) {
        throw new Error('Login response did not include a ticket.');
    }

    return {
        ...session,
        characters: Array.isArray(session.characters) ? session.characters : [],
    };
}

/** Creates a character owned by the account whose credentials match; does not issue a ticket. */
export async function createCharacter(
    host: string,
    port: number,
    username: string,
    password: string,
    characterName: string,
): Promise<AuthCharacter> {
    return await postJson<AuthCharacter>(`${authBaseUrl(host, port)}/auth/characters`, {
        username,
        password,
        characterName,
    });
}
