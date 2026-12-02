# Tasks: M1 — Infinite Canvas cơ bản

**Input**: Design documents from `/specs/004-m1-infinite-canvas/`
**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md)

**Tests**: Core model + persistence + asset copy (unit test). Evidence **không screenshot**.

## Format: `[ID] [P?] [Story] Description`

---

## Phase 1: Core — canvas model + persistence

### Task 1: T001 Canvas model

- [ ] T001 `CreatorFlow.Core/Canvas/`: `CanvasDocument` (nodes/edges), `CanvasNode` (id/type/x/y/data), `CanvasEdge` (id/source/target), `CanvasNodeType` (text|image|video|audio), `CanvasNodeData` (textContent?, assetPath?) — public API có XML doc.

### Task 2: T002 CanvasStore (persistence + nghiệp vụ)

- [ ] T002 `CanvasStore`: `LoadAsync`/`SaveAsync` qua `IWorkspaceFiles` (camelCase), `AddNode`, `RemoveNode` (xóa kèm edge liên quan), `AddEdge`, `MoveNode`, `AddAssetAsync` (copy file vào `assets/`, exclusive create + tự tạo thư mục assets). File `canvas.json` hỏng → exception rõ (UI đề nghị tạo mới).

### Task 3: T003 [P] Test Core (RED trước)

- [ ] T003 `CanvasStoreTests`: roundtrip save/load giữ node/edge/vị trí/nội dung; RemoveNode xóa kèm edge; AddAsset exclusive không ghi đè + tự tạo assets/; load file hỏng → lỗi rõ. Viết test TRƯỚC implementation, xem FAIL rồi mới code.

**Checkpoint**: Core canvas pass unit test.

---

## Phase 2: Spike Z.Blazor.Diagrams

### Task 4: T004 Thêm package + spike canvas trống

- [ ] T004 Thêm `Z.Blazor.Diagrams` 3.0.5 vào `CreatorFlow.UI`; tạo `Pages/Canvas.razor` (route `/canvas/{projectName}`) render được diagram trống với pan/zoom trong app Windows; ghi nhận hiệu năng/các lỗi interop vào ledger (không cần screenshot).

---

## Phase 3: UI — nodes, edges, assets, save

### Task 5: T005 Node widgets + thêm/di chuyển/xóa

- [ ] T005 `TextNodeWidget.razor` (edit text), `AssetNodeWidget.razor` (preview img/video/audio theo assetPath); thêm node từ toolbar; kéo vị trí cập nhật model; xóa node (kèm edge).

### Task 6: T006 Edges + zoom/pan

- [ ] T006 Tạo/xóa edge giữa 2 node (link từ port); zoom/pan hoạt động; dữ liệu edge lưu source/target đúng.

### Task 7: T007 Asset picker + preview

- [ ] T007 Chọn file từ máy → copy vào `assets/` (exclusive), tạo node image/video/audio tương ứng; preview hiển thị/phát được; asset không tồn tại → báo lỗi rõ.

### Task 8: T008 Lưu/mở canvas trong project

- [ ] T008 Nút Lưu → `canvas.json`; mở project từ `/projects` → link sang `/canvas/{projectName}` render lại đúng; file hỏng → báo lỗi + nút tạo canvas mới.

---

## Phase 4: Evidence + commit

### Task 9: T009 Verify + evidence

- [ ] T009 Full suite pass (47 + mới); build App Windows 0 error; `npm run build` trước; ghi `specs/004-m1-infinite-canvas/evidence/test-results.txt` + `run-notes.md` (không screenshot); user xác nhận thao tác canvas.

### Task 10: T010 Commit

- [ ] T010 Commit theo nhóm (core+test / spike+ui / evidence), message tiếng Việt.

---

## Dependencies

- T001 → T002 → T003 (TDD).
- T004 (spike) sau T003; T005/T006 sau T004; T007 sau T002; T008 sau T005–T007.
- T009/T010 cuối.

## Notes

- Z.Blazor.Diagrams chỉ ở UI (RCL) — Core thuần BCL.
- Nếu spike cho thấy lib không đạt (hiệu năng/không tương thích WebView) → dừng, báo user chọn lib thay thế (Drawflow interop).
