import React from 'react';
import '@testing-library/jest-dom';
import { act, cleanup, render, screen } from '@testing-library/react';
import AdminSystemStatusPage from './AdminSystemStatusPage';
import { getSystemStatus } from '../../api/systemStatus';
import { handleApiError } from '../../utils/handleApiError';

jest.mock('../../api/systemStatus', () => ({
  getSystemStatus: jest.fn(),
  downloadKubernetesLogs: jest.fn(),
}));
jest.mock('../../utils/handleApiError', () => ({ handleApiError: jest.fn() }));
jest.mock('../../components/notify/NotifyProvider', () => ({ useNotify: () => ({}) }));
jest.mock('../../features/cluster/ClusterTopologyPanel', () => () => <div>Топология нод</div>);

beforeEach(() => {
  jest.clearAllMocks();
  Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' });
});
afterEach(() => {
  cleanup();
});

test('disabled telemetry keeps the Kubernetes screen and reports the actual unavailable state', async () => {
  getSystemStatus.mockRejectedValue({ response: { status: 503, data: { code: 'KUBERNETES_TELEMETRY_DISABLED' } } });
  await act(async () => { render(<AdminSystemStatusPage />); });

  expect(screen.getByText(/TASKFORGE \/ KUBERNETES/)).toBeInTheDocument();
  expect(screen.getByRole('alert')).toHaveTextContent('Телеметрия Kubernetes отключена');
  expect(screen.queryByRole('button', { name: /Сменить Primary/ })).not.toBeInTheDocument();
  expect(screen.getByText('Топология нод')).toBeInTheDocument();
});

test('a stale legacy response cannot activate the retired Primary/Standby interface', async () => {
  getSystemStatus.mockResolvedValue({ schemaVersion: 2, nodes: [{ id: 'legacy-primary' }], summary: { activeNode: 'legacy-primary' } });
  await act(async () => { render(<AdminSystemStatusPage />); });

  expect(screen.getByRole('alert')).toHaveTextContent('Не удалось обновить состояние Kubernetes');
  expect(screen.queryByText('legacy-primary')).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Сменить Primary/ })).not.toBeInTheDocument();
});

test('unmount aborts the request and a late completion cannot report a new UI error', async () => {
  let reject;
  getSystemStatus.mockReturnValue(new Promise((_, fail) => { reject = fail; }));
  let page;
  await act(async () => { page = render(<AdminSystemStatusPage />); });
  const signal = getSystemStatus.mock.calls[0][0].signal;
  page.unmount();
  expect(signal.aborted).toBe(true);
  await act(async () => { reject(new Error('request cancelled')); });
  expect(handleApiError).not.toHaveBeenCalled();
});
