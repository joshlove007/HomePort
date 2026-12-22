// The plan approval page (PlanPage): it's served with frame-ancestors 'none', but the admin's own navigation can reach
// it inside a frame that loaded another admin page first. Approving only happens in a window of its own.
export function isTopLevel() {
  try {
    return window.top === window.self;
  } catch {
    return false;
  }
}