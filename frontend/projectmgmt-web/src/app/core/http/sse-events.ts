export interface SseJsonEvent {
  type: string;
  payload: unknown;
}

/** Read JSON events across network fragments and all SSE line endings. */
export async function* readSseJsonEvents(stream: ReadableStream<Uint8Array>): AsyncGenerator<SseJsonEvent> {
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  let eventType = 'message';
  let dataLines: string[] = [];
  let finished = false;

  try {
    while (!finished) {
      const result = await reader.read();
      finished = result.done;
      buffer += finished ? decoder.decode() : decoder.decode(result.value, { stream: true });
      const lineEnding = finished ? /\r\n|\r|\n/ : /\r\n|\n|\r(?!$)/;
      let boundary: RegExpExecArray | null;
      while ((boundary = lineEnding.exec(buffer))) {
        const line = buffer.slice(0, boundary.index);
        buffer = buffer.slice(boundary.index + boundary[0].length);
        if (line === '') {
          const rawData = dataLines.join('\n');
          const type = eventType;
          eventType = 'message';
          dataLines = [];
          if (!rawData) continue;
          let payload: unknown;
          try {
            payload = JSON.parse(rawData);
          } catch {
            // A malformed event must not discard subsequent complete events.
            continue;
          }
          yield { type, payload };
        } else if (!line.startsWith(':')) {
          const separator = line.indexOf(':');
          const field = separator < 0 ? line : line.slice(0, separator);
          let value = separator < 0 ? '' : line.slice(separator + 1);
          if (value.startsWith(' ')) value = value.slice(1);
          if (field === 'event') eventType = value || 'message';
          if (field === 'data') dataLines.push(value);
        }
      }
    }
    // SSE requires a blank line to dispatch; discard an incomplete final event.
  } finally {
    try {
      if (!finished) await reader.cancel();
    } finally {
      reader.releaseLock();
    }
  }
}
