import React from "react";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import ForgotPasswordPage from "./ForgotPasswordPage";
import { AuthApi } from "../api/auth";

jest.mock("../api/auth", () => ({
  AuthApi: {
    getPasswordRecoveryStatus: jest.fn(),
    resetPasswordRecovery: jest.fn(),
  },
}));

beforeEach(() => {
  jest.clearAllMocks();
  AuthApi.getPasswordRecoveryStatus.mockResolvedValue({ stage: "password", identity: "local-test" });
});

async function openForm() {
  render(<MemoryRouter future={{ v7_startTransition: true, v7_relativeSplatPath: true }}><ForgotPasswordPage /></MemoryRouter>);
  return screen.findByLabelText("Новый пароль");
}

const setInput = (input, value) => fireEvent.change(input, { target: { value } });
const submit = () => fireEvent.click(screen.getByRole("button", { name: "Изменить пароль" }));

test("показывает требования и не отправляет короткий или пустой пароль", async () => {
  const password = await openForm();
  submit();
  expect(screen.getByText("Пароль должен быть не короче 8 символов.")).toBeTruthy();
  setInput(password, "short");
  submit();
  expect(password.getAttribute("aria-invalid")).toBe("true");
  expect(AuthApi.resetPasswordRecovery).not.toHaveBeenCalled();
});

test("показывает ошибки пробельного и слишком длинного пароля", async () => {
  const password = await openForm();
  setInput(password, "        ");
  expect(screen.getByText("Пароль не может состоять только из пробелов.")).toBeTruthy();
  submit();
  setInput(password, "x".repeat(257));
  expect(screen.getByText("Пароль слишком длинный.")).toBeTruthy();
  submit();
  expect(AuthApi.resetPasswordRecovery).not.toHaveBeenCalled();
});

test("показывает несовпадение и отправляет совпадающий допустимый пароль", async () => {
  AuthApi.resetPasswordRecovery.mockResolvedValue({ login: "local-test" });
  const password = await openForm();
  const confirmation = screen.getByLabelText("Повторите новый пароль");
  setInput(password, "valid-pass");
  setInput(confirmation, "different-pass");
  expect(screen.getByText("Пароли не совпадают.")).toBeTruthy();
  submit();
  expect(AuthApi.resetPasswordRecovery).not.toHaveBeenCalled();
  setInput(confirmation, "valid-pass");
  expect(screen.queryByText("Пароли не совпадают.")).toBeNull();
  submit();
  await waitFor(() => expect(AuthApi.resetPasswordRecovery).toHaveBeenCalledWith("valid-pass"));
  expect(await screen.findByText("Пароль восстановлен")).toBeTruthy();
});

test("показывает ответ сервера, когда новый пароль совпадает со старым", async () => {
  AuthApi.resetPasswordRecovery.mockRejectedValue({ response: { status: 400, data: { message: "Новый пароль должен отличаться от предыдущего." } } });
  const password = await openForm();
  setInput(password, "valid-pass");
  setInput(screen.getByLabelText("Повторите новый пароль"), "valid-pass");
  submit();
  expect(await screen.findByText("Новый пароль должен отличаться от предыдущего.")).toBeTruthy();
  expect(screen.queryByText("Пароль восстановлен")).toBeNull();
});
