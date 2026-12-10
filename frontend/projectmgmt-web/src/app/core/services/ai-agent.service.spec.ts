import { provideHttpClient } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TOKEN_STORE } from '../auth/token-store';
import { AiAgentService } from './ai-agent.service';
import { IdentityService } from './identity.service';

describe('AI event streaming', () => {
  let service: AiAgentService;

  beforeEach(() => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(),
      { provide: TOKEN_STORE, useValue: { getAccessToken: () => 'test-token' } },
      { provide: IdentityService, useValue: { authState: signal({ token: 'test-token' }) } }
    ] });
    service = TestBed.inject(AiAgentService);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    TestBed.resetTestingModule();
  });

  function respond(body: string, fragmentSize = 1) {
    const bytes = new TextEncoder().encode(body);
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        for (let offset = 0; offset < bytes.length; offset += fragmentSize) {
          controller.enqueue(bytes.slice(offset, offset + fragmentSize));
        }
        controller.close();
      }
    });
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(stream)));
    return stream;
  }

  it.each(['\n', '\r\n', '\r'])('reads fragmented UTF-8 and multiline JSON with %j delimiters', async newline => {
    const stream = respond([
      ': keepalive', '', 'event: thought_stream', 'data: {"delta":',
      'data: "Xin chào"}', '', '', 'event: completed',
      'data: {"sessionId":"s1","taskCount":1}', '', ''
    ].join(newline));
    const onThoughtDelta = vi.fn();
    const onCompleted = vi.fn();
    await service.streamDecomposeSprint({ projectId: 'p1', prompt: 'plan' }, { onThoughtDelta, onCompleted });
    expect(onThoughtDelta).toHaveBeenCalledExactlyOnceWith('Xin chào');
    expect(onCompleted).toHaveBeenCalledExactlyOnceWith({ sessionId: 's1', taskCount: 1 });
    expect(stream.locked).toBe(false);
  });

  it('skips invalid JSON while delivering the following valid event', async () => {
    respond('event: thought_stream\ndata: {broken}\n\nevent: thought_stream\ndata: {"delta":"ok"}\n\n');
    const onThoughtDelta = vi.fn();
    await service.streamDecomposeSprint({ projectId: 'p1' }, { onThoughtDelta });
    expect(onThoughtDelta).toHaveBeenCalledExactlyOnceWith('ok');
  });

  it('propagates subscriber errors and releases the stream reader', async () => {
    const stream = respond('event: thought_stream\ndata: {"delta":"ok"}\n\n');
    const failure = new Error('Unable to update the proposal');
    await expect(service.streamDecomposeSprint({ projectId: 'p1' }, {
      onThoughtDelta: () => { throw failure; }
    })).rejects.toBe(failure);
    expect(stream.locked).toBe(false);
  });
});
