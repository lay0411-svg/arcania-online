import { SaveCharacterResult, type SaveCharacterAck } from '../proto/generated/network';

/**
 * Client-side view of the Phase 1-4 save ACK protocol.
 *
 * - `idle`: nothing requested yet in this session.
 * - `saving`: a SaveCharacterRequest is in flight; the character is NOT marked saved yet.
 * - `saved`: a successful SaveCharacterAck arrived for the latest request (only then is it "saved").
 * - `retryable`: the latest request failed or the connection dropped before its ACK arrived; the player can retry.
 */
export type CharacterSaveStatus = 'idle' | 'saving' | 'saved' | 'retryable';

export interface CharacterSaveState {
    status: CharacterSaveStatus;
    /** Request id of the latest save attempt, if any. */
    requestId?: string;
    /** Last save version confirmed by the server (or reported on a stale-version refusal). */
    saveVersion: bigint;
    /** Failure text when status is retryable. */
    error?: string;
    /** Raw failure result when status is retryable. */
    result?: SaveCharacterResult;
}

export interface CharacterSaveRequestPayload {
    requestId: string;
    clientSequence: bigint;
    expectedVersion: bigint;
}

export type SendCharacterSaveRequest = (request: CharacterSaveRequestPayload) => boolean;

const MAX_REQUEST_ID_LENGTH = 64;

/**
 * Tracks character save requests and ACKs. It never marks a save as done on its own: only a success ACK moves the
 * state to `saved`. Failures (and a dropped connection while saving) leave the state `retryable`.
 */
export class CharacterSaveManager {
    private status: CharacterSaveStatus = 'idle';
    private requestId: string | undefined;
    private expectedVersion = 0n;
    private sequence = 0n;
    private error: string | undefined;
    private result: SaveCharacterResult | undefined;
    private counter = 0;

    /** Current snapshot for UI. */
    public getState(): CharacterSaveState {
        return {
            status: this.status,
            requestId: this.requestId,
            saveVersion: this.expectedVersion,
            error: this.error,
            result: this.result,
        };
    }

    /** True while a request is awaiting its ACK. */
    public isSaving(): boolean {
        return this.status === 'saving';
    }

    /**
     * Starts a new save request. Refuses while another request is still in flight (avoiding an accidental duplicate);
     * allowed from `idle`, `saved` and `retryable`.
     */
    public beginSave(send: SendCharacterSaveRequest): boolean {
        if (this.status === 'saving') {
            return false;
        }

        this.sequence += 1n;
        const requestId = this.createRequestId();
        const sent = send({ requestId, clientSequence: this.sequence, expectedVersion: this.expectedVersion });
        if (!sent) {
            // The socket was not open: nothing left the client, so the save stays retryable.
            this.status = 'retryable';
            this.error = 'Not connected to the server.';
            this.result = SaveCharacterResult.SAVE_CHARACTER_RESULT_FAILED;
            return false;
        }

        this.requestId = requestId;
        this.status = 'saving';
        this.error = undefined;
        this.result = undefined;
        return true;
    }

    /** Applies a SaveCharacterAck received from the server. Returns the updated state. */
    public handleAck(ack: SaveCharacterAck): CharacterSaveState {
        // Ignore an ACK for something that is not the in-flight request (e.g. an old request after reconnect).
        if (this.status !== 'saving' || !this.requestId || ack.requestId !== this.requestId) {
            return this.getState();
        }

        if (ack.success) {
            this.expectedVersion = ack.saveVersion;
            this.status = 'saved';
            this.error = undefined;
            this.result = SaveCharacterResult.SAVE_CHARACTER_RESULT_OK;
            return this.getState();
        }

        // On a stale version / sequence refusal the server reports the version it currently holds, which is exactly
        // what the retry has to send back as expected_version.
        if (ack.result === SaveCharacterResult.SAVE_CHARACTER_RESULT_STALE_VERSION) {
            this.expectedVersion = ack.saveVersion;
        }

        this.status = 'retryable';
        this.error = ack.message || 'Save failed.';
        this.result = ack.result;
        return this.getState();
    }

    /** Called when the socket closes: an in-flight save can no longer get its ACK and becomes retryable. */
    public handleDisconnect(): CharacterSaveState {
        if (this.status === 'saving') {
            this.status = 'retryable';
            this.error = 'Connection closed before the save was confirmed.';
            this.result = SaveCharacterResult.SAVE_CHARACTER_RESULT_FAILED;
        }

        return this.getState();
    }

    /** Resets per-connection tracking; the save version is re-learned from the server. */
    public reset(): void {
        this.status = 'idle';
        this.requestId = undefined;
        this.expectedVersion = 0n;
        this.sequence = 0n;
        this.error = undefined;
        this.result = undefined;
    }

    private createRequestId(): string {
        this.counter += 1;
        const random = typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function'
            ? crypto.randomUUID()
            : `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
        const id = `save-${random}`;
        return id.length > MAX_REQUEST_ID_LENGTH ? id.slice(0, MAX_REQUEST_ID_LENGTH) : id;
    }
}
