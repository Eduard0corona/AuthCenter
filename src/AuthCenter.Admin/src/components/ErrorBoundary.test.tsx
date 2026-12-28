import { render, screen } from "@testing-library/react";
import { ErrorBoundary } from "./ErrorBoundary";

function Outdated(): never {
  throw new TypeError("Failed to fetch dynamically imported module: /x.js");
}

beforeEach(() => { vi.spyOn(console, "error").mockImplementation(() => undefined); });
afterEach(() => { vi.restoreAllMocks(); });

it("speaks of the console unless the frontend names itself", () => {
  const { unmount } = render(<ErrorBoundary><Outdated /></ErrorBoundary>);
  expect(screen.getByRole("heading")).toHaveTextContent("Hay una versión nueva de la consola");
  unmount();

  render(<ErrorBoundary updatedTitle="Hay una versión nueva del panel"><Outdated /></ErrorBoundary>);
  expect(screen.getByRole("heading")).toHaveTextContent("Hay una versión nueva del panel");
  expect(document.body).not.toHaveTextContent("consola");
});
