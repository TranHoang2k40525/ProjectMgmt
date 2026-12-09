import { TestBed } from '@angular/core/testing';
import { HubConnection, HubConnectionBuilder, HubConnectionState } from '@microsoft/signalr';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RealtimeService } from './realtime.service';

const connection = {
  state: 'Disconnected', on: vi.fn(), off: vi.fn(), start: vi.fn().mockResolvedValue(undefined),
  onreconnecting: vi.fn(), onreconnected: vi.fn(), onclose: vi.fn()
};

describe('Realtime subscriptions', () => {
  beforeEach(() => {
    TestBed.resetTestingModule();
    vi.clearAllMocks();
    connection.state = HubConnectionState.Disconnected;
    vi.spyOn(HubConnectionBuilder.prototype, 'build').mockReturnValue(connection as unknown as HubConnection);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    TestBed.resetTestingModule();
  });

  it('registers a handler once and removes the exact wrapped callback on unsubscribe', async () => {
    const service = TestBed.inject(RealtimeService);
    const handler = vi.fn<(value: { id: string }) => void>();
    const unsubscribe = service.on('Changed', handler);
    service.on('Changed', handler);
    await service.connect();
    expect(connection.on).toHaveBeenCalledTimes(1);
    const callback = connection.on.mock.calls[0][1] as (payload: unknown) => void;
    callback({ id: 'item-1' });
    expect(handler).toHaveBeenCalledExactlyOnceWith({ id: 'item-1' });
    unsubscribe();
    expect(connection.off).toHaveBeenCalledExactlyOnceWith('Changed', callback);
    unsubscribe();
    expect(connection.off).toHaveBeenCalledTimes(1);
  });

  it('does not attach handlers that were removed before connecting', async () => {
    const service = TestBed.inject(RealtimeService);
    const unsubscribe = service.on('Changed', vi.fn());
    unsubscribe();
    await service.connect();
    expect(connection.on).not.toHaveBeenCalled();
  });
});
