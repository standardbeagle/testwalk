// The starter kit's product: purchase orders a customer drafts and a manager decides. Its rules are written apart
// from models/order.kdl, so the model can catch the code disagreeing with the spec.
#pragma once
#include <map>
#include <optional>
#include <string>

namespace orders {

// The contract's refusal codes; empty when the action was taken.
using Refusal = std::string;
inline const Refusal kForbidden = "forbidden";
inline const Refusal kInvalidTransition = "invalid_transition";
inline const Refusal kNotFound = "not_found";

class Store {
 public:
  // R1: a customer drafts an order; returns its id, or nullopt with the refusal in `why`.
  std::optional<int> draft(const std::string& actor, const std::string& role, Refusal& why);
  // R2-R5: takes `verb` on order `id` as `role`; returns the refusal, empty when taken.
  Refusal act(int id, const std::string& verb, const std::string& role);
  // The order's status ("draft", "submitted", ...), or nullopt for no such order.
  std::optional<std::string> status(int id) const;

 private:
  std::map<int, std::string> status_;
  int next_ = 0;
};

}  // namespace orders
