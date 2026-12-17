#include <gtest/gtest.h>

#include "orders.h"

TEST(Orders, ADraftIsSubmittedThenApproved) {
  orders::Store store;
  orders::Refusal why;
  int id = *store.draft("cara", "customer", why);
  EXPECT_EQ(store.act(id, "submit", "customer"), "");
  EXPECT_EQ(store.act(id, "approve", "manager"), "");
  EXPECT_EQ(store.status(id), "approved");
}

TEST(Orders, ASubmittedOrderCannotBeCancelled) {
  orders::Store store;
  orders::Refusal why;
  int id = *store.draft("cara", "customer", why);
  store.act(id, "submit", "customer");
  EXPECT_EQ(store.act(id, "cancel", "customer"), orders::kInvalidTransition);
}
