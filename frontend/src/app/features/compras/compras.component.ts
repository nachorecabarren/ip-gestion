import { Component, OnInit, inject, signal } from '@angular/core';
import { ConfirmService } from '../../shared/services/confirm.service';
import { AuthService } from '../../core/services/auth.service';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router } from '@angular/router';
import { FormBuilder, FormGroup, FormArray, Validators, ReactiveFormsModule } from '@angular/forms';
import { ApiService } from '../../core/services/api.service';
import { Purchase, Entity, CatalogModel, CatalogAccessory, CatalogLocation, StockItem, PurchaseBulkItem, STORAGE_OPTIONS } from '../../shared/models/models';
import { ImeiScannerComponent } from '../../shared/components/imei-scanner/imei-scanner.component';
import { PaginationComponent, PageParams } from '../../shared/components/pagination/pagination.component';
import { EscapeCloseDirective } from '../../shared/directives/escape-close.directive';
import { AutoFocusDirective } from '../../shared/directives/auto-focus.directive';
import { openIfQueryParam } from '../../shared/utils/open-via-query-param';
import { confirmDiscard } from '../../shared/utils/confirm-discard';

@Component({
  selector: 'app-compras',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, ImeiScannerComponent, PaginationComponent, EscapeCloseDirective, AutoFocusDirective],
  templateUrl: './compras.component.html',
  styleUrls: ['./compras.component.scss']
})
export class ComprasComponent implements OnInit {
  private api = inject(ApiService);
  private fb = inject(FormBuilder);
  private confirm = inject(ConfirmService);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  auth = inject(AuthService);

  purchases = signal<Purchase[]>([]);
  total = signal(0);
  page = signal(1);
  pageSize = signal(100);
  loading = signal(true);
  showModal = signal(false);
  submitting = signal(false);
  error = signal('');
  activeTab = signal<'device' | 'bulk'>('device');

  providers = signal<Entity[]>([]);
  models = signal<CatalogModel[]>([]);
  accessories = signal<CatalogAccessory[]>([]);
  locations = signal<CatalogLocation[]>([]);

  addAccessoryOpenIndex = signal<number | null>(null);
  newAccessoryName = signal('');
  addingAccessory = signal(false);
  editingPurchaseId = signal<string | null>(null);

  // Pago de la compra: sale de caja ahora, o queda como deuda con el proveedor.
  payMode = signal<'paid' | 'account'>('paid');
  payMethod = signal('USD_CASH');
  payRate = signal(0);
  tcBlue = signal(0);

  form!: FormGroup;
  readonly storageOptions = STORAGE_OPTIONS;

  ngOnInit() {
    this.initForm();
    this.loadPurchases();
    this.api.getEntities('PROVIDER').subscribe(r => this.providers.set(r.items));
    this.api.getCatalogModels().subscribe(m => this.models.set(m));
    this.api.getCatalogAccessories().subscribe(a => this.accessories.set(a));
    this.api.getCatalogLocations().subscribe(l => this.locations.set(l));
    this.api.getTcBlue().subscribe(r => { this.tcBlue.set(r.rate); this.payRate.set(r.rate); });
    openIfQueryParam(this.route, this.router, 'nueva', () => this.openModal('device'));
  }

  initForm() {
    this.form = this.fb.group({
      providerId: [null],
      purchaseDate: [new Date().toISOString().split('T')[0], Validators.required],
      type: ['DEVICE'],
      notes: [''],
      deviceItems: this.fb.array([]),
      bulkItems: this.fb.array([]),
    });
  }

  get deviceItems() { return this.form.get('deviceItems') as FormArray; }
  get bulkItems() { return this.form.get('bulkItems') as FormArray; }

  addDevice(existing?: StockItem) {
    this.deviceItems.push(this.fb.group({
      id: [existing?.id ?? null],
      modelId: [existing?.modelId ?? null, Validators.required],
      imeiSerial: [existing?.imeiSerial ?? ''],
      color: [existing?.color ?? ''],
      storageGb: [existing?.storageGb ?? null],
      condition: [existing?.condition ?? 'NEW', Validators.required],
      batteryPct: [existing?.batteryPct ?? null],
      costUsd: [existing?.costUsd ?? 0, [Validators.required, Validators.min(0.01)]],
      suggestedPriceUsd: [existing?.suggestedPriceUsd ?? 0, [Validators.required, Validators.min(0.01)]],
      wholesalePriceUsd: [existing?.wholesalePriceUsd ?? null],
      locationId: [existing?.locationId ?? null],
      notes: [existing?.notes ?? ''],
    }));
  }

  removeDevice(i: number) { this.deviceItems.removeAt(i); }

  addBulk(existing?: PurchaseBulkItem) {
    this.bulkItems.push(this.fb.group({
      id: [existing?.id ?? null],
      accessoryId: [existing?.accessoryId ?? null, Validators.required],
      modelId: [null],
      color: [existing?.color ?? ''],
      quantity: [existing?.quantity ?? 1, [Validators.required, Validators.min(1)]],
      costUsd: [existing?.costUsd ?? 0, [Validators.required, Validators.min(0.01)]],
      suggestedPriceUsd: [existing?.suggestedPriceUsd ?? 0, [Validators.required, Validators.min(0.01)]],
    }));
  }

  removeBulk(i: number) {
    this.bulkItems.removeAt(i);
    this.addAccessoryOpenIndex.set(null);
  }

  openAddAccessory(i: number) {
    this.newAccessoryName.set('');
    this.addAccessoryOpenIndex.set(i);
  }

  cancelAddAccessory() {
    this.addAccessoryOpenIndex.set(null);
  }

  addAccessory(i: number) {
    const name = this.newAccessoryName().trim();
    if (!name) return;
    this.addingAccessory.set(true);
    this.api.createCatalogAccessory(name).subscribe({
      next: (accessory) => {
        this.accessories.update(list => [...list, accessory]);
        this.bulkItems.at(i).patchValue({ accessoryId: accessory.id });
        this.addAccessoryOpenIndex.set(null);
        this.addingAccessory.set(false);
      },
      error: () => this.addingAccessory.set(false),
    });
  }

  loadPurchases() {
    this.loading.set(true);
    this.api.getPurchases(this.page(), this.pageSize()).subscribe({
      next: r => { this.purchases.set(r.items); this.total.set(r.total); this.loading.set(false); }
    });
  }

  onPageParams(p: PageParams) {
    this.page.set(p.page);
    this.pageSize.set(p.pageSize);
    this.loadPurchases();
  }

  openModal(kind: 'device' | 'bulk') {
    this.initForm();
    this.editingPurchaseId.set(null);
    this.activeTab.set(kind);
    this.form.patchValue({ type: kind === 'device' ? 'DEVICE' : 'ACCESSORY' });
    this.addAccessoryOpenIndex.set(null);
    this.error.set('');
    this.payMode.set('paid');
    this.payMethod.set('USD_CASH');
    this.payRate.set(this.tcBlue());
    this.showModal.set(true);
  }

  isArs(method: string) { return method === 'ARS_CASH' || method === 'ARS_TR' || method === 'MERCADOPAGO'; }

  get payAmount(): number {
    return this.isArs(this.payMethod()) ? Math.round(this.totalCosto * this.payRate()) : Math.round(this.totalCosto * 100) / 100;
  }

  openEditModal(p: Purchase) {
    this.initForm();
    this.editingPurchaseId.set(p.id);
    this.activeTab.set(p.type === 'DEVICE' ? 'device' : 'bulk');
    this.form.patchValue({
      providerId: p.providerId ?? '',
      purchaseDate: p.purchaseDate.split('T')[0],
      type: p.type,
      notes: p.notes ?? '',
    });
    p.stockItems.forEach(item => this.addDevice(item));
    p.bulkItems.forEach(item => this.addBulk(item));
    this.addAccessoryOpenIndex.set(null);
    this.error.set('');
    this.showModal.set(true);
  }

  async dismissModal() {
    if (!(await confirmDiscard(this.confirm, this.form))) return;
    this.editingPurchaseId.set(null);
    this.showModal.set(false);
  }

  submit() {
    this.error.set('');

    if (this.activeTab() === 'device' && this.deviceItems.length === 0) {
      this.error.set('Agregá al menos un iPhone antes de guardar.');
      return;
    }
    if (this.activeTab() === 'bulk' && this.bulkItems.length === 0) {
      this.error.set('Agregá al menos un accesorio antes de guardar.');
      return;
    }
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      this.error.set('Completá los campos obligatorios marcados en rojo.');
      return;
    }

    this.submitting.set(true);
    const v = this.form.value;
    const editingId = this.editingPurchaseId();

    if (editingId) {
      const dto = {
        providerId: v.providerId || null,
        purchaseDate: v.purchaseDate,
        notes: v.notes,
        deviceItems: v.deviceItems,
        bulkItems: v.bulkItems,
      };
      this.api.updatePurchase(editingId, dto).subscribe({
        next: () => { this.showModal.set(false); this.editingPurchaseId.set(null); this.loadPurchases(); this.submitting.set(false); },
        error: (e) => {
          this.submitting.set(false);
          this.error.set(e?.error?.error || e?.error?.title || `Error ${e?.status}`);
        }
      });
      return;
    }

    if (this.payMode() === 'account' && !v.providerId) {
      this.submitting.set(false);
      this.error.set('Para dejar la compra a cuenta corriente elegí un proveedor.');
      return;
    }
    const ars = this.isArs(this.payMethod());
    if (this.payMode() === 'paid' && ars && !(this.payRate() > 1)) {
      this.submitting.set(false);
      this.error.set('Cargá el tipo de cambio del pago en pesos.');
      return;
    }
    const payments = this.payMode() === 'paid' && this.totalCosto > 0
      ? [{ method: this.payMethod(), currency: ars ? 'ARS' : 'USD', amount: this.payAmount, exchangeRateUsd: ars ? this.payRate() : 1 }]
      : [];

    const dto = {
      providerId: v.providerId || null,
      purchaseDate: v.purchaseDate,
      type: v.type,
      notes: v.notes,
      deviceItems: v.deviceItems,
      bulkItems: v.bulkItems,
      payments,
    };
    this.api.createPurchase(dto).subscribe({
      next: () => { this.showModal.set(false); this.loadPurchases(); this.submitting.set(false); },
      error: (e) => {
        this.submitting.set(false);
        this.error.set(e?.error?.error || e?.error?.title || `Error ${e?.status}`);
      }
    });
  }

  async voidPurchase(id: string) {
    if (!await this.confirm.open('¿Anular esta compra? Esta acción no se puede deshacer.')) return;
    this.api.voidPurchase(id).subscribe({
      next: () => this.loadPurchases(),
      error: (e) => alert(e?.error?.error || e?.error?.title || 'No se pudo anular la compra.'),
    });
  }

  viewingPurchase = signal<Purchase | null>(null);

  viewDetail(p: Purchase) {
    this.viewingPurchase.set(p);
  }

  closeDetail() {
    this.viewingPurchase.set(null);
  }

  getItemCount(p: Purchase): number {
    return p.stockItems.length + p.bulkItems.reduce((sum, b) => sum + b.quantity, 0);
  }

  getStatusClass(s: string) {
    return ({ ACTIVE: 'badge--green', PENDING: 'badge--amber', CANCELLED: 'badge--red', DELIVERED: 'badge--blue' } as Record<string,string>)[s] ?? 'badge--gray';
  }
  getStatusLabel(s: string) {
    return ({ ACTIVE: 'Activa', PENDING: 'Pendiente', CANCELLED: 'Anulada', DELIVERED: 'Entregada' } as Record<string,string>)[s] ?? s;
  }

  onImeiScanned(index: number, value: string) {
    this.deviceItems.at(index).patchValue({ imeiSerial: value });
  }

  get totalCosto() {
    const d = this.deviceItems.controls.reduce((s, c) => s + (c.get('costUsd')?.value || 0), 0);
    const b = this.bulkItems.controls.reduce((s, c) => s + (c.get('costUsd')?.value || 0) * (c.get('quantity')?.value || 1), 0);
    return d + b;
  }
}
