import { copyContents } from "./clipboard";

describe("copying the text of an element", () => {
  const element = document.createElement("code");
  element.textContent = "app-1";
  document.body.append(element);

  it("uses the clipboard", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.assign(navigator, { clipboard: { writeText } });
    expect(await copyContents(element)).toBe(true);
    expect(writeText).toHaveBeenCalledWith("app-1");
  });

  it("leaves it selected without permission, or without a clipboard at all", async () => {
    for (const clipboard of [{ writeText: vi.fn().mockRejectedValue(new Error("No")) }, undefined]) {
      window.getSelection()?.removeAllRanges();
      Object.assign(navigator, { clipboard });
      expect(await copyContents(element)).toBe(false);
      expect(window.getSelection()?.toString()).toBe("app-1");
    }
  });
});
