using System.Collections.Generic;
using Mafi;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Entities;
using Mafi.Core.Products;

namespace CaptainParty.Sync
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

        public WorldGoods(IEntitiesManager entities)
        {
            m_entities = entities;
        }

        /// <summary>
        /// Takes up to <paramref name="quantity"/> of a product out of storage. Returns how much was actually
        /// taken, which may be less, and is what may then be offered to a partner.
        /// </summary>
        public int Withdraw(ProductProto product, int quantity)
        {
            var remaining = quantity;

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

        /// <summary>How much of a product this captain currently has, for showing against a partner's request.</summary>
        public int CountAvailable(ProductProto product)
        {
            var total = 0;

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
