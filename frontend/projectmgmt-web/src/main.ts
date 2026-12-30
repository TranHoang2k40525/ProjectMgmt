import { bootstrapApplication } from '@angular/platform-browser';
import { appConfig } from './app/app.config';
import { App } from './app/app';
import { environment } from './environments/environment';

/** MSW giả lập các endpoint backend chưa có (xem src/mocks); tắt bằng `environment.mockMissingApis`. */
async function startMocks(): Promise<void> {
  if (!environment.mockMissingApis) {
    // Gỡ bỏ Service Worker MSW tồn dư trên trình duyệt và dọn cache tổ chức giả lập cũ nếu trước đó từng bật mock.
    if (typeof navigator !== 'undefined' && 'serviceWorker' in navigator) {
      const registrations = await navigator.serviceWorker.getRegistrations();
      await Promise.all(
        registrations
          .filter(reg => reg.active?.scriptURL.includes('mockServiceWorker.js') || reg.waiting?.scriptURL.includes('mockServiceWorker.js') || reg.installing?.scriptURL.includes('mockServiceWorker.js'))
          .map(reg => reg.unregister())
      );
    }
    try {
      if (typeof localStorage !== 'undefined') localStorage.removeItem('pm-msw-workspace-db-v1');
    } catch {
      /* Bỏ qua nếu trình duyệt chặn localStorage. */
    }
    return;
  }
  const { startMockWorker } = await import('./mocks/browser');
  await startMockWorker();
}

startMocks()
  .catch(error => console.error('Không khởi động được MSW:', error))
  .then(() => bootstrapApplication(App, appConfig))
  .catch((err) => console.error(err));
