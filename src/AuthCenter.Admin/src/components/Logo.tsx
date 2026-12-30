import { type ReactNode, useState } from "react";

/** A logo that somebody else hosts. Until it is seen, if it ever is, what it is for stays in its place. */
export function Logo({ src, children }: { src: string | null | undefined; children: ReactNode }) {
  const [seen, setSeen] = useState("");
  if (!src) return children;
  const isSeen = seen === src;
  return (
    <>
      <img key={src} src={src} alt="" hidden={!isSeen} onLoad={({ currentTarget: { naturalWidth, naturalHeight } }) => { if (naturalWidth && naturalHeight) setSeen(src); }} />
      {isSeen ? null : children}
    </>
  );
}
