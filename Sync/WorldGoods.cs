// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Generic;
using Mafi.Collections;
using Mafi;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Shipyard;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Entities;
using Mafi.Core;
using Mafi.Core.Products;

namespace HarbourParty.Sync
{
    /// <summary>
    /// Moves traded goods in and out of this captain's storages.
    /// </summary>
    /// <remarks>
    /// Storages are the only place loose goods can sit, so a shipment is spread across whichever ones already
    /// hold the product. Nothing is created or destroyed beyond what a storage actually accepts or gives up:
    /// <see cref="Storage.AddAsMuchAs"/> and <see cref="Storage.RemoveAsMuchAs"/> both report what they really
    /// did, and those numbers are what get reported back to the trading partner.
    /// </remarks>
    public sealed class WorldGoods
    {
        private readonly IEntitiesManager m_entities;
        private readonly TradeDockManager m_tradeDock;

        public WorldGoods(IEntitiesManager entities, TradeDockManager tradeDock)
        {
            m_entities = entities;
            m_tradeDock = tradeDock;
        }

        /// <summary>The trading dock, when one has been built.</summary>
        private TradeDock dock
        {
            get
            {
                if (m_tradeDock == null)
                {
                    return null;
                }

                var option = m_tradeDock.TradeDock;

                return option.HasValue ? option.Value : null;
            }
        }

        /// <summary>
        /// Takes up to <paramref name="quantity"/> of a product out of storage. Returns how much was actually
        /// taken, which may be less, and is what may then be offered to a partner.
        /// </summary>
        public int Withdraw(ProductProto product, int quantity)
        {
            var remaining = quantity;

            // Sent from the dock first, mirroring where arrivals land, so a player can stage goods for a friend
            // by moving them to the dock exactly as they would for a quick trade.
            var tradeDock = dock;

            if (tradeDock != null)
            {
                var fromDock = tradeDock.RemoveAsMuchAs(new ProductQuantity(product, new Quantity(remaining)));

                remaining -= fromDock.Value;
            }

            foreach (var storage in storagesHolding(product))
            {
                if (remaining <= 0)
                {
                    break;
                }

                var removed = storage.RemoveAsMuchAs(new Quantity(remaining));

                remaining -= removed.Value;
            }

            return quantity - remaining;
        }

        /// <summary>
        /// Puts up to <paramref name="quantity"/> of a product into storage. Returns how much fitted.
        /// </summary>
        /// <remarks>
        /// Storages already holding the product are filled first, and only then empty ones that could take it.
        /// Topping up an existing pile is almost always what the player wants; claiming an empty storage for a
        /// product they were saving it for would be a rude surprise, so it is the last resort.
        /// </remarks>
        public int Deposit(ProductProto product, int quantity)
        {
            var remaining = quantity;

            // Straight into the trading dock, where quick trades already land. Scattering a gift across whichever
            // storages happened to hold that product left the player with no single place to look for what just
            // arrived, and could quietly top up a storage they were deliberately keeping low.
            var tradeDock = dock;

            if (tradeDock != null)
            {
                tradeDock.StoreProduct(new ProductQuantity(product, new Quantity(remaining)));

                return quantity;
            }

            foreach (var storage in storagesHolding(product))
            {
                if (remaining <= 0)
                {
                    break;
                }

                var added = storage.AddAsMuchAs(new Quantity(remaining));

                remaining -= added.Value;
            }

            if (remaining > 0)
            {
                foreach (var storage in emptyStoragesAccepting(product))
                {
                    if (remaining <= 0)
                    {
                        break;
                    }

                    if (!storage.AssignProduct(product))
                    {
                        continue;
                    }

                    var added = storage.AddAsMuchAs(new Quantity(remaining));

                    remaining -= added.Value;
                }
            }

            return quantity - remaining;
        }

        /// <summary>
        /// How much of a product can actually be sent right now.
        /// </summary>
        /// <remarks>
        /// Deliberately excludes shipyards. They hold cargo, but every route into them is write-only -
        /// <c>IOverflowProductsStorage</c> exposes only StoreProduct and their buffers are
        /// <c>IProductBufferReadOnly</c> - so nothing can take goods back out. Counting them would make this
        /// number promise goods the send cannot deliver, which is worse than reading low.
        /// </remarks>
        public int CountAvailable(ProductProto product)
        {
            var total = 0;
            var tradeDock = dock;

            if (tradeDock != null)
            {
                total += tradeDock.GetCargoQuantityOf(product).Value;
            }


            foreach (var storage in storagesHolding(product))
            {
                total += storage.CurrentQuantity.Value;
            }

            return total;
        }

        /// <summary>
        /// Storages currently holding the given product.
        /// </summary>
        /// <remarks>
        /// Matched on the prototype id rather than by reference. Reference equality looked correct but reported
        /// zero of a product the player plainly had, so identity is compared the way the rest of the mod compares
        /// products - by id.
        /// </remarks>
        private IEnumerable<Storage> storagesHolding(ProductProto product)
        {
            foreach (var storage in m_entities.GetAllEntitiesOfType<Storage>())
            {
                if (storage.StoredProduct.HasValue && storage.StoredProduct.Value.Id == product.Id)
                {
                    yield return storage;
                }
            }
        }

        /// <summary>
        /// How much of a product is sitting in shipyards.
        /// </summary>
        /// <remarks>
        /// Shipyards hold cargo like any other building but expose no per-product query, so the whole manifest is
        /// peeked and summed. Counted because a player looking at their stock counts it, and a total that ignored
        /// it read as wrong.
        /// </remarks>
        private int countInShipyardsUnsendable(ProductProto product)
        {
            var total = 0;
            var cache = new Lyst<ProductQuantity>();

            foreach (var shipyard in m_entities.GetAllEntitiesOfType<Shipyard>())
            {
                cache.Clear();
                shipyard.PeekAllCargo(cache);

                foreach (var cargo in cache)
                {
                    if (cargo.Product != null && cargo.Product.Id == product.Id)
                    {
                        total += cargo.Quantity.Value;
                    }
                }
            }

            return total;
        }

        private IEnumerable<Storage> emptyStoragesAccepting(ProductProto product)
        {
            foreach (var storage in m_entities.GetAllEntitiesOfType<Storage>())
            {
                if (!storage.StoredProduct.HasValue && storage.IsProductSupported(product))
                {
                    yield return storage;
                }
            }
        }
    }
}
