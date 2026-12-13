import { CommonModule } from '@angular/common';
import { Component, Inject, ViewEncapsulation } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { NZ_MODAL_DATA, NzModalRef, NzModalService } from 'ng-zorro-antd/modal';

export type DmsConfirmVariant = 'danger' | 'primary' | 'success' | 'warning';

export interface DmsConfirmOptions {
  /** Colour of the icon badge and the action button. */
  variant?: DmsConfirmVariant;
  /** Bootstrap-icons class for the badge, e.g. 'bi-trash3-fill'. A sensible one is picked per variant when omitted. */
  icon?: string;
  title: string;
  /** Plain text. Wrap a part in **double asterisks** to show it in bold (names, version numbers). Never rendered as HTML. */
  message?: string;
  /** Tinted box under the message (e.g. "Once authorized, this document will be locked."). */
  note?: string;
  noteIcon?: string;
  /** Adds a text box under the message. `required` keeps the action button disabled until something is typed. */
  reason?: { label: string; placeholder?: string; required?: boolean; maxLength?: number; rows?: number };
  okText: string;
  okIcon?: string;
  /**
   * Runs when the action button is clicked. The popup stays open (button shows a spinner) while a returned Promise is
   * pending and closes when it settles; a rejected Promise is not swallowed. Receives the typed reason, trimmed.
   */
  onOk: (reason: string) => void | Promise<unknown>;
  onCancel?: () => void;
}

const DEFAULT_ICONS: Record<DmsConfirmVariant, string> = {
  danger: 'bi-trash3-fill',
  primary: 'bi-pencil-fill',
  success: 'bi-check-lg',
  warning: 'bi-exclamation-triangle-fill',
};

/**
 * The one confirmation popup used across DMS: coloured icon badge, bold title, message, optional note / reason box and a
 * single wide action button, with the close (X) at the top right.
 *
 * Open it with `openDmsConfirm(...)` below.
 */
@Component({
  selector: 'app-dms-confirm',
  imports: [CommonModule, FormsModule],
  encapsulation: ViewEncapsulation.None,
  template: `
    <div class="dmsc" [ngClass]="'dmsc--' + variant">
      <div class="dmsc-badge"><span class="dmsc-badge-in"><i class="bi" [ngClass]="icon"></i></span></div>
      <h3 class="dmsc-title">{{ data.title }}</h3>

      <p class="dmsc-msg" *ngIf="parts.length">
        <ng-container *ngFor="let p of parts"
          ><b *ngIf="p.bold; else plain">{{ p.text }}</b
          ><ng-template #plain>{{ p.text }}</ng-template></ng-container
        >
      </p>

      <div class="dmsc-note" *ngIf="data.note">
        <i class="bi" [ngClass]="data.noteIcon || 'bi-info-circle'"></i>
        <span>{{ data.note }}</span>
      </div>

      <div class="dmsc-reason" *ngIf="data.reason">
        <label for="dmscReason"
          >{{ data.reason.label }}
          <span class="dmsc-req" *ngIf="data.reason.required">(Required)</span></label
        >
        <textarea
          id="dmscReason"
          [rows]="data.reason.rows || 4"
          [attr.maxlength]="data.reason.maxLength || 1000"
          [placeholder]="data.reason.placeholder || ''"
          [(ngModel)]="reason"
          [disabled]="busy"
        ></textarea>
      </div>

      <button type="button" class="dmsc-ok" [disabled]="!canSubmit" (click)="ok()">
        <span class="spinner-border spinner-border-sm" role="status" aria-hidden="true" *ngIf="busy"></span>
        <i class="bi" [ngClass]="data.okIcon" *ngIf="!busy && data.okIcon"></i>
        {{ data.okText }}
      </button>
    </div>
  `,
  styles: [
    `
      .dms-confirm-modal .ant-modal-content {
        border-radius: 22px;
        padding: 0;
        box-shadow: 0 24px 60px rgba(30, 41, 59, 0.22);
      }
      .dms-confirm-modal .ant-modal-body {
        padding: 32px 32px 28px;
      }
      .dms-confirm-modal .ant-modal-close {
        top: 18px;
        right: 18px;
        color: #475569;
      }
      .dmsc {
        text-align: center;
        --dmsc-main: #2563eb;
        --dmsc-soft: #dbeafe;
        --dmsc-tint: #eff6ff;
      }
      .dmsc--danger {
        --dmsc-main: #be123c;
        --dmsc-soft: #ffe4e6;
        --dmsc-tint: #fff1f2;
      }
      .dmsc--success {
        --dmsc-main: #15803d;
        --dmsc-soft: #dcfce7;
        --dmsc-tint: #ecf8ef;
      }
      .dmsc--warning {
        --dmsc-main: #d97706;
        --dmsc-soft: #fef3c7;
        --dmsc-tint: #fffbeb;
      }
      .dmsc-badge {
        width: 72px;
        height: 72px;
        margin: 0 auto 14px;
        border-radius: 50%;
        background: var(--dmsc-soft);
        display: flex;
        align-items: center;
        justify-content: center;
      }
      .dmsc-badge-in {
        width: 44px;
        height: 44px;
        border-radius: 50%;
        background: var(--dmsc-main);
        color: #fff;
        display: flex;
        align-items: center;
        justify-content: center;
        font-size: 20px;
      }
      .dmsc-title {
        margin: 0 0 12px;
        font-size: 20px;
        font-weight: 700;
        color: #1e293b;
      }
      .dmsc-msg {
        margin: 0 0 16px;
        font-size: 14px;
        line-height: 1.6;
        color: #334155;
        overflow-wrap: anywhere;
      }
      .dmsc-note {
        display: flex;
        align-items: center;
        gap: 12px;
        margin: 0 0 18px;
        padding: 12px 16px;
        border-radius: 12px;
        background: var(--dmsc-tint);
        color: #334155;
        font-size: 13.5px;
        line-height: 1.5;
        text-align: left;
      }
      .dmsc-note .bi {
        color: var(--dmsc-main);
        font-size: 18px;
        flex-shrink: 0;
      }
      .dmsc-reason {
        margin: 0 0 18px;
        text-align: left;
      }
      .dmsc-reason label {
        display: block;
        margin-bottom: 6px;
        font-size: 14px;
        font-weight: 600;
        color: #1e293b;
      }
      .dmsc-req {
        color: #b91c1c;
      }
      .dmsc-reason textarea {
        width: 100%;
        padding: 10px 14px;
        border: 1px solid #cbd5e1;
        border-radius: 12px;
        font-size: 14px;
        resize: vertical;
        outline: none;
      }
      .dmsc-reason textarea:focus {
        border-color: var(--dmsc-main);
      }
      .dmsc-ok {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        gap: 8px;
        min-width: 160px;
        padding: 10px 28px;
        border: 0;
        border-radius: 12px;
        background: var(--dmsc-main);
        color: #fff;
        font-size: 15px;
        font-weight: 700;
        box-shadow: 0 8px 18px -6px var(--dmsc-main);
        cursor: pointer;
      }
      .dmsc-ok:disabled {
        opacity: 0.55;
        cursor: not-allowed;
        box-shadow: none;
      }
      /* A popup without a note or reason box (Delete / Update) gets a full-width button, as in the design. */
      .dmsc:not(:has(.dmsc-reason)):not(:has(.dmsc-note)) .dmsc-ok {
        width: 100%;
      }
    `,
  ],
})
export class DmsConfirmModal {
  reason = '';
  busy = false;

  constructor(
    private modalRef: NzModalRef,
    @Inject(NZ_MODAL_DATA) public data: DmsConfirmOptions,
  ) {}

  get variant(): DmsConfirmVariant {
    return this.data.variant || 'primary';
  }

  get icon(): string {
    return this.data.icon || DEFAULT_ICONS[this.variant];
  }

  /** "Are you sure you want to authorize **Doc**, **1.0**?" -> plain / bold pieces, so no HTML is ever injected. */
  get parts(): { text: string; bold: boolean }[] {
    const msg = this.data.message || '';
    return msg
      .split('**')
      .map((text, i) => ({ text, bold: i % 2 === 1 }))
      .filter((p) => p.text !== '');
  }

  get canSubmit(): boolean {
    if (this.busy) return false;
    return !this.data.reason?.required || this.reason.trim().length > 0;
  }

  async ok(): Promise<void> {
    if (!this.canSubmit) return;
    this.busy = true;
    this.modalRef.updateConfig({ nzClosable: false, nzKeyboard: false });
    try {
      await this.data.onOk(this.reason.trim());
    } finally {
      this.busy = false;
      this.modalRef.close();
    }
  }
}

/** Opens the DMS confirmation popup. Closing it with the X, the Esc key or a click outside does nothing but close it. */
export function openDmsConfirm(modal: NzModalService, options: DmsConfirmOptions) {
  const ref = modal.create({
    nzContent: DmsConfirmModal,
    nzData: options,
    nzFooter: null,
    nzClosable: true,
    nzWidth: 460,
    nzCentered: true,
    nzMaskClosable: false,
    nzClassName: 'dms-confirm-modal',
    nzOnCancel: () => options.onCancel?.(),
  });
  return ref;
}
