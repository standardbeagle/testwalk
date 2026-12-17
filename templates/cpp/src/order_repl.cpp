// The product's command surface: `draft <actor> <role>`, `act <id> <verb> <role>`, `status <id>`, one per line.
// Answers `ok [id]`, `refused <code>`, a status, or `none`.
#include <iostream>
#include <sstream>

#include "orders.h"

int main() {
  orders::Store store;
  std::string line;
  while (std::getline(std::cin, line)) {
    std::istringstream in(line);
    std::string command;
    in >> command;
    if (command == "draft") {
      std::string actor, role;
      in >> actor >> role;
      orders::Refusal why;
      auto id = store.draft(actor, role, why);
      std::cout << (id ? "ok " + std::to_string(*id) : "refused " + why) << std::endl;
    } else if (command == "act") {
      int id = 0;
      std::string verb, role;
      in >> id >> verb >> role;
      auto why = store.act(id, verb, role);
      std::cout << (why.empty() ? std::string("ok") : "refused " + why) << std::endl;
    } else if (command == "status") {
      int id = 0;
      in >> id;
      std::cout << store.status(id).value_or("none") << std::endl;
    } else {
      std::cout << "refused unknown_command" << std::endl;
    }
  }
}
