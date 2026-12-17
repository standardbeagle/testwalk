#include "orders.h"

namespace orders {

namespace {
struct Move {
  const char* role;
  std::map<std::string, std::string> from;  // state -> state
};

const std::map<std::string, Move>& moves() {
  static const std::map<std::string, Move> m = {
      {"submit", {"customer", {{"draft", "submitted"}}}},
      {"approve", {"manager", {{"submitted", "approved"}}}},
      {"reject", {"manager", {{"submitted", "rejected"}}}},
      {"revise", {"customer", {{"rejected", "draft"}}}},
      {"cancel", {"customer", {{"draft", "cancelled"}, {"rejected", "cancelled"}}}},
  };
  return m;
}
}  // namespace

std::optional<int> Store::draft(const std::string&, const std::string& role, Refusal& why) {
  if (role != "customer") {
    why = kForbidden;
    return std::nullopt;
  }
  status_[++next_] = "draft";
  return next_;
}

Refusal Store::act(int id, const std::string& verb, const std::string& role) {
  auto order = status_.find(id);
  if (order == status_.end()) return kNotFound;
  auto move = moves().find(verb);
  if (move == moves().end()) return "unknown_action";
  if (role != move->second.role) return kForbidden;
  auto to = move->second.from.find(order->second);
  if (to == move->second.from.end()) return kInvalidTransition;
  order->second = to->second;
  return {};
}

std::optional<std::string> Store::status(int id) const {
  auto order = status_.find(id);
  if (order == status_.end()) return std::nullopt;
  return order->second;
}

}  // namespace orders
