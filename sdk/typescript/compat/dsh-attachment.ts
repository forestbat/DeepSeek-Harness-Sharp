export class AttachmentStore {
  constructor(_options?: any) {}
  get(_id?: any): any { return undefined; }
  save(_attachment?: any): any { return undefined; }
}

export function AttachmentId(value: any): string {
  return String(value);
}

export const ImageMediaType: any = {
  Png: "image/png",
  Jpeg: "image/jpeg",
  Gif: "image/gif",
  Webp: "image/webp",
};

export class ImageAttachmentRef {
  attachmentId?: string;
  mediaType?: string;
  bytes?: number;
  width?: number;
  height?: number;
  name?: string;
  constructor(options?: any) {
    if (options && typeof options === "object") {
      this.attachmentId = options.attachmentId;
      this.mediaType = options.mediaType;
      this.bytes = options.bytes;
      this.width = options.width;
      this.height = options.height;
      this.name = options.name;
    }
  }
}

export function SaveImageAttachment(_value?: any): any {
  return undefined;
}
