import { fireEvent, render, screen } from "@testing-library/react";
import { Logo } from "./Logo";

const image = () => document.querySelector("img")!;
const size = (width: number, height: number) => {
  Object.defineProperties(image(), { naturalWidth: { value: width }, naturalHeight: { value: height } });
  fireEvent.load(image());
};

it("shows what it is for until the logo is seen, and again when another one does not load", () => {
  const { rerender } = render(<Logo src="https://acme.test/logo.png">AC</Logo>);
  expect(screen.getByText("AC")).toBeVisible();
  expect(image()).not.toBeVisible();
  size(40, 40);
  expect(image()).toBeVisible();
  expect(screen.queryByText("AC")).toBeNull();

  rerender(<Logo src="https://acme.test/gone.png">AC</Logo>);
  fireEvent.error(image());
  expect(screen.getByText("AC")).toBeVisible();
  expect(image()).not.toBeVisible();
});

it("does not take a drawing without a size for a logo", () => {
  render(<Logo src="https://acme.test/empty.svg">AC</Logo>);
  size(0, 0);
  expect(screen.getByText("AC")).toBeVisible();
});

it("asks for nothing without an address", () => {
  render(<Logo src={null}>AC</Logo>);
  expect(screen.getByText("AC")).toBeVisible();
  expect(document.querySelector("img")).toBeNull();
});
